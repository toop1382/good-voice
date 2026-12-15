using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace Server.Core
{
    /// <summary>
    /// WebSocket ISendChannel — sends binary WebSocket messages.
    /// Each WebSocket message IS one voice packet (no length prefix needed).
    /// Thread-safe and non-blocking via a packet send queue.
    /// Drops packets if client is too slow to maintain low latency.
    /// </summary>
    public sealed class WebSocketSendChannel : ISendChannel, IDisposable
    {
        private readonly WebSocket _ws;
        private readonly ConcurrentQueue<(byte[] buf, int length)> _sendQueue = new();
        private readonly SemaphoreSlim _queueSignal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private volatile bool _alive = true;
        private const int MaxQueueSize = 12;

        public string Protocol => "WebSocket";
        public bool IsAlive => _alive && _ws.State == WebSocketState.Open;

        public WebSocketSendChannel(WebSocket ws)
        {
            _ws = ws;
            Task.Run(SendLoopAsync);
        }

        public void Send(byte[] data, int offset, int length)
        {
            if (!IsAlive) return;

            byte[] copy = ArrayPool<byte>.Shared.Rent(length);
            Buffer.BlockCopy(data, offset, copy, 0, length);

            bool dropped = false;
            if (_sendQueue.Count >= MaxQueueSize && _sendQueue.TryDequeue(out var oldItem))
            {
                dropped = true;
                if (oldItem.buf != null) ArrayPool<byte>.Shared.Return(oldItem.buf);
            }

            _sendQueue.Enqueue((copy, length));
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
                            var segment = new ArraySegment<byte>(item.buf, 0, item.length);
                            await _ws.SendAsync(segment, WebSocketMessageType.Binary, true, ct);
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
