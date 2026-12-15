using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Client.Network
{
    /// <summary>
    /// TCP voice transport — reliable, ordered delivery with length-prefix framing.
    /// Frame format: [4-byte uint32 LE length][N bytes packet data]
    ///
    /// TCP_NODELAY is set to avoid Nagle algorithm adding ~40ms delay.
    /// Use when UDP is blocked by firewalls, or when packet ordering matters.
    /// Connects to server TCP port (default 50006).
    /// </summary>
    public class TcpVoiceTransport : IVoiceTransport
    {
        private const int HeaderSize = 28;

        public string Protocol    => "TCP";
        public bool   IsConnected { get; private set; }
        public bool   AllowSelfEcho { get; set; }
        public int    ClientId    { get; set; }
        public int    RoomId      { get; private set; }

        public event Action<int, byte[], int, uint, long> OnAudioReceived;
        public event Action<double>           OnHandshakeAck;
        public event Action<bool>             OnRoomJoinAck;
        public event Action                   OnDisconnected;
        public event Action<double>           OnHeartbeatAck;
        public event Action<int, string>      OnUserJoined;
        public event Action<int>              OnUserLeft;

        private readonly string _host;
        private readonly int    _port;
        private TcpClient       _tcp;
        private NetworkStream   _stream;
        private CancellationTokenSource _cts;
        private TaskCompletionSource<bool> _handshakeTcs;
        private int   _audioSeq;
        private long  _lastHandshakeMs;
        private readonly ConcurrentQueue<(byte[] buf, int length)> _sendQueue = new();
        private readonly SemaphoreSlim _queueSignal = new(0);
        private Task _sendLoopTask;
        private const int MaxQueueSize = 12;

        public TcpVoiceTransport(string host, int port, int clientId)
        {
            _host = host; _port = port; ClientId = clientId;
        }

        public async Task<bool> ConnectAsync(string metadata = "", CancellationToken ct = default)
        {
            try
            {
                _tcp = new TcpClient { NoDelay = true };
                _tcp.ReceiveBufferSize = 256 * 1024;
                _tcp.SendBufferSize    = 256 * 1024;
                // ConnectAsync(host, port) — 3-arg overload with CancellationToken
                // is only available in .NET 6+; Unity uses an older runtime.
                var connectTask = _tcp.ConnectAsync(_host, _port);
                var timeoutTask = Task.Delay(5000, ct); // 5-second connect timeout
                if (await Task.WhenAny(connectTask, timeoutTask) == timeoutTask)
                    throw new TimeoutException("TCP connect timed out.");
                await connectTask; // rethrow any socket exception
                _stream = _tcp.GetStream();
                _cts = new CancellationTokenSource();
                _handshakeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                IsConnected = true;
                _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
                _sendLoopTask = Task.Run(() => SendLoopAsync(_cts.Token));
                SendHandshake(metadata);

                var handshakeTimeoutTask = Task.Delay(5000, ct);
                if (await Task.WhenAny(_handshakeTcs.Task, handshakeTimeoutTask) == handshakeTimeoutTask)
                {
                    Disconnect();
                    throw new TimeoutException("Handshake timed out.");
                }

                await _handshakeTcs.Task;
                Debug.Log($"[TcpTransport] Connected to {_host}:{_port} as client {ClientId}");
                return true;
            }
            catch (Exception ex) { Debug.LogError($"[TcpTransport] Connect failed: {ex.Message}"); return false; }
        }

        public void JoinRoom(int roomId, string metadata = "")
        {
            RoomId = roomId;
            byte[] metadataBytes = System.Text.Encoding.UTF8.GetBytes(metadata ?? string.Empty);
            EnqueuePacket(2, roomId, ClientId, 0, NowMs(), metadataBytes, 0, metadataBytes.Length);
        }

        public void SendAudio(byte[] opus, int len)
        {
            if (!IsConnected) return;
            uint seq = unchecked((uint)Interlocked.Increment(ref _audioSeq));
            EnqueuePacket(3, RoomId, ClientId, seq, NowMs(), opus, 0, len);
        }

        public void SendHeartbeat()
        {
            if (!IsConnected) return;
            EnqueuePacket(4, RoomId, ClientId, 0, NowMs(), null, 0, 0);
        }

        public void Disconnect()
        {
            IsConnected = false;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            try { _tcp?.Close(); } catch { }
        }

        private void SendHandshake(string metadata)
        {
            _lastHandshakeMs = NowMs();
            byte[] metadataBytes = System.Text.Encoding.UTF8.GetBytes(metadata ?? string.Empty);
            EnqueuePacket(1, 0, ClientId, 0, _lastHandshakeMs, metadataBytes, 0, metadataBytes.Length);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            byte[] lenBuf = new byte[4];
            byte[] packetBuf = new byte[4096];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Read 4-byte length prefix
                    if (!await ReadExactAsync(_stream, lenBuf, 4, ct)) break;
                    uint msgLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                    if (msgLen == 0 || msgLen > 4096) break;

                    if (packetBuf.Length < (int)msgLen)
                        packetBuf = new byte[msgLen];

                    if (!await ReadExactAsync(_stream, packetBuf, (int)msgLen, ct)) break;

                    ParsePacket(packetBuf, (int)msgLen);
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException ex) { Debug.LogWarning($"[TcpTransport] Recv: {ex.Message}"); }
            catch (Exception ex)   { Debug.LogError($"[TcpTransport] Recv error: {ex.Message}"); }

            IsConnected = false;
            OnDisconnected?.Invoke();
        }

        private void ParsePacket(byte[] buf, int len)
        {
            if (len < HeaderSize) return;
            int pktType    = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(0, 4));
            int senderId   = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(8, 4));
            int payloadLen = BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(24, 4));
            if (payloadLen < 0 || HeaderSize + payloadLen > len) return;

            switch (pktType)
            {
                case 1:
                    ClientId = senderId;
                    _handshakeTcs?.TrySetResult(true);
                    OnHandshakeAck?.Invoke(NowMs() - _lastHandshakeMs);
                    break;
                case 2:
                    bool ok = payloadLen >= 4 && BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(HeaderSize, 4)) == 1;
                    OnRoomJoinAck?.Invoke(ok);
                    break;
                case 3 when payloadLen > 0 && (AllowSelfEcho || senderId != ClientId):
                    {
                        byte[] opus = System.Buffers.ArrayPool<byte>.Shared.Rent(payloadLen);
                        try
                        {
                            Buffer.BlockCopy(buf, HeaderSize, opus, 0, payloadLen);
                            uint seq = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(12, 4));
                            long ts = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(16, 8));
                            OnAudioReceived?.Invoke(senderId, opus, payloadLen, seq, ts);
                        }
                        finally
                        {
                            System.Buffers.ArrayPool<byte>.Shared.Return(opus);
                        }
                    }
                    break;
                 case 4:
                    long heartbeatTs = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(16, 8));
                    double heartbeatRtt = NowMs() - heartbeatTs;
                    OnHeartbeatAck?.Invoke(heartbeatRtt);
                    break;
                case 5:
                    if (payloadLen >= 0)
                    {
                        string metadata = System.Text.Encoding.UTF8.GetString(buf, HeaderSize, payloadLen);
                        OnUserJoined?.Invoke(senderId, metadata);
                    }
                    break;
                case 6:
                    OnUserLeft?.Invoke(senderId);
                    break;
            }
        }

         private void EnqueuePacket(int type, int room, int client, uint seq, long ts, byte[] payload, int payloadOffset, int payloadLen)
         {
             if (!IsConnected || _stream == null) return;

             int packetLen = HeaderSize + payloadLen;
             int frameLen = 4 + packetLen;
             byte[] frame = ArrayPool<byte>.Shared.Rent(frameLen);
             BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)packetLen);
             WriteHeader(frame.AsSpan(4, HeaderSize), type, room, client, seq, ts, payloadLen);
             if (payloadLen > 0 && payload != null)
             {
                 Buffer.BlockCopy(payload, payloadOffset, frame, 4 + HeaderSize, payloadLen);
             }

             bool dropped = false;
             if (_sendQueue.Count >= MaxQueueSize && _sendQueue.TryDequeue(out var oldItem))
             {
                 dropped = true;
                 if (oldItem.buf != null) ArrayPool<byte>.Shared.Return(oldItem.buf);
             }

             _sendQueue.Enqueue((frame, frameLen));
             if (!dropped)
             {
                 try { _queueSignal.Release(); }
                 catch (ObjectDisposedException) { }
                 catch (SemaphoreFullException) { }
             }
         }

         private async Task SendLoopAsync(CancellationToken ct)
         {
             try
             {
                 while (!ct.IsCancellationRequested && IsConnected && _stream != null)
                 {
                     await _queueSignal.WaitAsync(ct);
                     if (_sendQueue.TryDequeue(out var item))
                     {
                         try
                         {
                             await _stream.WriteAsync(item.buf, 0, item.length, ct);
                         }
                         finally
                         {
                             ArrayPool<byte>.Shared.Return(item.buf);
                         }
                     }
                 }
             }
             catch (OperationCanceledException) { }
             catch (Exception ex)
             {
                 Debug.LogWarning($"[TcpTransport] SendLoop error: {ex.Message}");
                 IsConnected = false;
                 OnDisconnected?.Invoke();
             }
         }

        private static void WriteHeader(Span<byte> buf, int type, int room, int client, uint seq, long ts, int payloadLen)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(0, 4),  type);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(4, 4),  room);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(8, 4),  client);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.Slice(12, 4), seq);
            BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(16, 8), ts);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(24, 4), payloadLen);
        }

        private static async Task<bool> ReadExactAsync(NetworkStream s, byte[] buf, int count, CancellationToken ct)
        {
            int read = 0;
            while (read < count)
            {
                int n = await s.ReadAsync(buf, read, count - read, ct);
                if (n == 0) return false;
                read += n;
            }
            return true;
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

         public void Dispose()
         {
             Disconnect();
             while (_sendQueue.TryDequeue(out var item))
             {
                 if (item.buf != null) ArrayPool<byte>.Shared.Return(item.buf);
             }
             _cts?.Dispose();
             _tcp?.Dispose();
             _queueSignal?.Dispose();
         }
    }
}
