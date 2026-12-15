using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Client.Network
{
    /// <summary>
    /// UDP voice transport — lowest latency, fire-and-forget.
    /// Refactored from UdpVoiceClient to implement IVoiceTransport.
    /// </summary>
    public class UdpVoiceTransport : IVoiceTransport
    {
        private const int HeaderSize    = 28;
        private const int MaxPacketSize = 2048;

        public string Protocol      => "UDP";
        public bool   IsConnected   { get; private set; }
        public bool   AllowSelfEcho { get; set; }
        public int    ClientId      { get; set; }
        public int    RoomId        { get; private set; }

        public event Action<int, byte[], int, uint, long> OnAudioReceived;
        public event Action<double>           OnHandshakeAck;
        public event Action<bool>             OnRoomJoinAck;
        public event Action                   OnDisconnected;
        public event Action<double>           OnHeartbeatAck;
        public event Action<int, string>      OnUserJoined;
        public event Action<int>              OnUserLeft;

        private readonly string _host;
        private readonly int    _port;
        private Socket          _socket;
        private IPEndPoint      _serverEP;
        private CancellationTokenSource _cts;
        private TaskCompletionSource<bool> _handshakeTcs;
        private int   _audioSeq;
        private long  _lastHandshakeMs;
        private readonly byte[] _sendBuffer = new byte[MaxPacketSize];
        private readonly object _sendLock = new object();

        public UdpVoiceTransport(string host, int port, int clientId)
        {
            _host = host; _port = port; ClientId = clientId;
        }

        public async Task<bool> ConnectAsync(string metadata = "", CancellationToken ct = default)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(_host);
                var ip = Array.Find(addrs, a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs[0];
                _serverEP = new IPEndPoint(ip, _port);
                _socket = new Socket(_serverEP.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _socket.ReceiveBufferSize = 512 * 1024;
                _socket.SendBufferSize    = 512 * 1024;
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
                try { _socket.IOControl((IOControlCode)(-1744830452), new byte[] { 0 }, null); } catch { }
#endif
                _socket.Bind(new IPEndPoint(_serverEP.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));
                _cts = new CancellationTokenSource();
                _handshakeTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));

                const int totalTimeoutMs = 5000;
                const int retryIntervalMs = 500;
                int elapsedMs = 0;
                while (elapsedMs < totalTimeoutMs && !_handshakeTcs.Task.IsCompleted)
                {
                    await SendHandshakeAsync(metadata);
                    var delayTask = Task.Delay(retryIntervalMs, ct);
                    if (await Task.WhenAny(_handshakeTcs.Task, delayTask) == _handshakeTcs.Task)
                        break;
                    elapsedMs += retryIntervalMs;
                }

                if (!_handshakeTcs.Task.IsCompleted)
                {
                    Disconnect();
                    throw new TimeoutException("Handshake timed out.");
                }

                await _handshakeTcs.Task;
                IsConnected = true;
                Debug.Log($"[UdpTransport] Connected to {_host}:{_port} as client {ClientId}");
                return true;
            }
            catch (Exception ex) { Debug.LogError($"[UdpTransport] Connect failed: {ex.Message}"); return false; }
        }

        public void JoinRoom(int roomId, string metadata = "")
        {
            RoomId = roomId;
            byte[] metadataBytes = System.Text.Encoding.UTF8.GetBytes(metadata ?? string.Empty);
            int len = HeaderSize + metadataBytes.Length;
            if (len > MaxPacketSize) len = MaxPacketSize; // Simple bounds check
            byte[] buf = new byte[len];
            int payloadLen = len - HeaderSize;
            WriteHeader(buf, 2, roomId, ClientId, 0, NowMs(), payloadLen);
            System.Buffer.BlockCopy(metadataBytes, 0, buf, HeaderSize, payloadLen);
            TrySend(buf, len);
        }

        public void SendAudio(byte[] opus, int len)
        {
            if (!IsConnected) return;
            if (HeaderSize + len > _sendBuffer.Length) return;
            uint seq = unchecked((uint)Interlocked.Increment(ref _audioSeq));
            lock (_sendLock)
            {
                WriteHeader(_sendBuffer, 3, RoomId, ClientId, seq, NowMs(), len);
                Buffer.BlockCopy(opus, 0, _sendBuffer, HeaderSize, len);
                TrySend(_sendBuffer, HeaderSize + len);
            }
        }

        public void SendHeartbeat()
        {
            if (!IsConnected) return;
            byte[] buf = new byte[HeaderSize];
            WriteHeader(buf, 4, RoomId, ClientId, 0, NowMs(), 0);
            TrySend(buf, buf.Length);
        }

        public void Disconnect()
        {
            IsConnected = false;
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            try { _socket?.Close(); } catch { }
        }

        private async Task SendHandshakeAsync(string metadata)
        {
            _lastHandshakeMs = NowMs();
            byte[] metadataBytes = System.Text.Encoding.UTF8.GetBytes(metadata ?? string.Empty);
            byte[] buf = new byte[HeaderSize + metadataBytes.Length];
            WriteHeader(buf, 1, 0, ClientId, 0, _lastHandshakeMs, metadataBytes.Length);
            System.Buffer.BlockCopy(metadataBytes, 0, buf, HeaderSize, metadataBytes.Length);
            await _socket.SendToAsync(new ArraySegment<byte>(buf), SocketFlags.None, _serverEP);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            byte[] buf = new byte[MaxPacketSize];
            EndPoint remote = new IPEndPoint(_serverEP.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var r = await _socket.ReceiveFromAsync(new ArraySegment<byte>(buf), SocketFlags.None, remote);
                    ProcessPacket(buf, r.ReceivedBytes);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException ex)
                {
                    if (ct.IsCancellationRequested) break;
                    if (ex.SocketErrorCode == SocketError.OperationAborted ||
                        ex.SocketErrorCode == SocketError.Interrupted ||
                        ex.SocketErrorCode == SocketError.NotSocket)
                    {
                        break;
                    }
                    Debug.LogWarning($"[UdpTransport] Transient recv error ({ex.SocketErrorCode}): {ex.Message}");
                }
                catch (Exception ex) { Debug.LogError($"[UdpTransport] Recv error: {ex.Message}"); }
            }
            IsConnected = false;
            OnDisconnected?.Invoke();
        }

        private void ProcessPacket(byte[] buf, int len) => ParsePacket(buf, len);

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
                    double rtt = NowMs() - _lastHandshakeMs;
                    OnHandshakeAck?.Invoke(rtt);
                    break;
                case 2:
                    bool ok = payloadLen >= 4 && BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(HeaderSize, 4)) == 1;
                    OnRoomJoinAck?.Invoke(ok);
                    break;
                case 3:
                    if (payloadLen > 0 && (AllowSelfEcho || senderId != ClientId))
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

        private void TrySend(byte[] data, int len)
        {
            try { _socket.SendTo(data, 0, len, SocketFlags.None, _serverEP); }
            catch (SocketException ex) { Debug.LogWarning($"[UdpTransport] Send: {ex.Message}"); }
        }

        private static void WriteHeader(byte[] buf, int type, int room, int client, uint seq, long ts, int payloadLen)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4),  type);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4, 4),  room);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8, 4),  client);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), seq);
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(16, 8), ts);
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(24, 4), payloadLen);
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        public void Dispose() { Disconnect(); _cts?.Dispose(); _socket?.Dispose(); }
    }
}
