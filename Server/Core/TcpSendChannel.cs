using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Server.Core
{
    /// <summary>
    /// TCP ISendChannel — writes length-prefixed frames to a NetworkStream.
    /// Frame format: [4-byte uint32 LE payload length][payload bytes]
    /// Thread-safe and non-blocking via a packet send queue.
    /// Drops packets if client is too slow to maintain low latency.
    /// </summary>
    public sealed class TcpSendChannel : ISendChannel, IDisposable
    {
        private readonly NetworkStream _stream;
        private readonly ConcurrentQueue<(byte[] buf, int length)> _sendQueue = new();
        private readonly SemaphoreSlim _queueSignal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private volatile bool _alive = true;
        private const int MaxQueueSize = 12;

        public string Protocol => "TCP";
        public bool IsAlive => _alive && _stream.Socket.Connected;

        public TcpSendChannel(NetworkStream stream)
        {
            _stream = stream;
            Task.Run(SendLoopAsync);
        }

        public void Send(byte[] data, int offset, int length)
        {
            if (!_alive) return;

            int frameLen = 4 + length;
            byte[] frame = ArrayPool<byte>.Shared.Rent(frameLen);
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)length);
            Buffer.BlockCopy(data, offset, frame, 4, length);

            bool dropped = false;
            if (_sendQueue.Count >= MaxQueueSize && _sendQueue.TryDequeue(out var oldItem))
            {
                dropped = true;
                if (oldItem.buf != null) ArrayPool<byte>.Shared.Return(oldItem.buf);
            }

            _sendQueue.Enqueue((frame, frameLen));
            if (!dropped)
            {
                try
                {
                    _queueSignal.Release();
                }
                catch (ObjectDisposedException) { }
                catch (SemaphoreFullException) { }
            }
        }

        private async Task SendLoopAsync()
        {
            var ct = _cts.Token;
            try
            {
                while (!ct.IsCancellationRequested && IsAlive)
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
            catch (Exception)
            {
                _alive = false;
            }
        }

        public void Dispose()
        {
            _alive = false;
            _cts.Cancel();
            while (_sendQueue.TryDequeue(out var item))
            {
                if (item.buf != null) ArrayPool<byte>.Shared.Return(item.buf);
            }
            try { _queueSignal.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }
}
