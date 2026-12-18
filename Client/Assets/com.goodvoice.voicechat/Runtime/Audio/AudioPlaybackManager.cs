using System;
using System.Collections.Concurrent;
using System.Threading;
using UnityEngine;

namespace Client.Audio
{
    /// <summary>
    /// Manages low-latency audio playback of received voice streams.
    /// Each remote client gets its own looping AudioClip + AudioSource,
    /// backed by a CircularAudioClip for robust out-of-order buffer writing.
    /// </summary>
    public class AudioPlaybackManager : IDisposable
    {
        private class RemoteStream
        {
            public AudioSource Source;
            public CircularAudioClip Clip;
            public int         LatestAbsoluteIndex = -1;
            public ConcurrentQueue<(int absoluteIndex, float[] pcm)> FrameQueue = new();
            private long       _lastActivityTimeMs;
            public long LastActivityTimeMs
            {
                get => Interlocked.Read(ref _lastActivityTimeMs);
                set => Interlocked.Exchange(ref _lastActivityTimeMs, value);
            }
            public volatile bool IsActive;
            public int         LastPlayPos;     // track the last playback position for clearing silence
            public bool        IsBuffering = true;
            public int         TargetDelayFrames;
            public long        LastStarvationTimeMs;
        }

        private readonly int _sampleRate;
        private readonly int _channels;
        private readonly int _frameSizeInSamples;
        private readonly int _clipFrames;        // ring-buffer length in frames (2 seconds)
        private readonly Transform _audioParent;

        private readonly float _frameMs;
        private readonly int _minTargetDelayFrames;
        private readonly int _initialTargetDelayFrames;
        private readonly int _maxTargetDelayFrames;
        private readonly int _starvationStepFrames;
        private readonly int _critLowDeltaFrames;
        private readonly int _modLowDeltaFrames;
        private readonly int _modHighDeltaFrames;
        private readonly int _critHighDeltaFrames;
        private readonly int _snapDeltaFrames;

        private readonly ConcurrentDictionary<int, RemoteStream> _streams = new();
        private volatile bool _disposed;
        // Fixed power-of-2 zero buffers (1..4096 floats) to clear AudioClip ranges with zero GC
        private static readonly float[][] _zeroBuffers = CreateZeroBuffers();

        private static float[][] CreateZeroBuffers()
        {
            var table = new float[13][]; // 2^0 = 1 up to 2^12 = 4096
            for (int i = 0; i < table.Length; i++)
            {
                table[i] = new float[1 << i];
            }
            return table;
        }

        private void ClearClipRange(AudioClip clip, int startSampleFrame, int sampleFrameCount)
        {
            if (sampleFrameCount <= 0) return;

            int remaining = sampleFrameCount;
            int pos = startSampleFrame % _clipFrames;
            while (remaining > 0)
            {
                int contiguous = Math.Min(remaining, _clipFrames - pos);
                int maxFramesInChunk = Math.Min(contiguous, 4096 / _channels);
                int pow = 0;
                while ((1 << (pow + 1)) <= maxFramesInChunk * _channels && pow + 1 < _zeroBuffers.Length)
                {
                    pow++;
                }
                // Ensure chunk floats are a multiple of _channels
                int chunkFloats = _zeroBuffers[pow].Length;
                int chunkFrames = chunkFloats / _channels;
                if (chunkFrames <= 0)
                {
                    chunkFrames = 1;
                    chunkFloats = _channels;
                }
                if (chunkFrames > contiguous)
                {
                    // Find largest power-of-2 <= contiguous * _channels
                    int targetFloats = contiguous * _channels;
                    pow = 0;
                    while ((1 << (pow + 1)) <= targetFloats && pow + 1 < _zeroBuffers.Length)
                        pow++;
                    chunkFloats = _zeroBuffers[pow].Length;
                    chunkFrames = chunkFloats / _channels;
                    if (chunkFrames <= 0) break;
                }

                clip.SetData(_zeroBuffers[pow], pos);
                pos = (pos + chunkFrames) % _clipFrames;
                remaining -= chunkFrames;
            }
        }

        private void ClearClipWrap(AudioClip clip, int startPos, int endPos)
        {
            if (endPos == startPos) return;
            if (endPos > startPos)
            {
                ClearClipRange(clip, startPos, endPos - startPos);
            }
            else
            {
                ClearClipRange(clip, startPos, _clipFrames - startPos);
                if (endPos > 0)
                {
                    ClearClipRange(clip, 0, endPos);
                }
            }
        }

        /// <param name="sampleRate">e.g. 48000</param>
        /// <param name="channels">1 = mono</param>
        /// <param name="frameSizeInSamples">Frames per Opus packet, e.g. 480</param>
        /// <param name="audioParent">Parent Transform for AudioSource GameObjects</param>
        public AudioPlaybackManager(int sampleRate, int channels, int frameSizeInSamples, Transform audioParent)
        {
            _sampleRate         = sampleRate;
            _channels           = channels;
            _frameSizeInSamples = frameSizeInSamples;
            _clipFrames         = sampleRate * 2; // 2-second ring buffer per remote client
            _audioParent        = audioParent;

            _frameMs = frameSizeInSamples * 1000f / sampleRate;
            _minTargetDelayFrames     = Math.Max(2, (int)Math.Ceiling(40f / _frameMs));
            _initialTargetDelayFrames = Math.Max(3, (int)Math.Ceiling(60f / _frameMs));
            _maxTargetDelayFrames     = Math.Max(_initialTargetDelayFrames,
                Math.Min(_clipFrames / (4 * _frameSizeInSamples), (int)Math.Ceiling(400f / _frameMs)));
            _starvationStepFrames     = Math.Max(2, (int)Math.Ceiling(30f / _frameMs));

            _critLowDeltaFrames  = Math.Max(2, (int)Math.Ceiling(40f / _frameMs));
            _modLowDeltaFrames   = Math.Max(1, (int)Math.Ceiling(20f / _frameMs));
            _modHighDeltaFrames  = Math.Max(1, (int)Math.Ceiling(20f / _frameMs));
            _critHighDeltaFrames = Math.Max(2, (int)Math.Ceiling(40f / _frameMs));
            _snapDeltaFrames     = Math.Max(6, (int)Math.Ceiling(120f / _frameMs));
        }

        /// <summary>
        /// Queue decoded PCM audio from a remote client for playback.
        /// Thread-safe — call from the receive/decode thread.
        /// </summary>
        public void EnqueueAudio(int clientId, int absoluteIndex, float[] pcmFloats)
        {
            if (_disposed)
            {
                System.Buffers.ArrayPool<float>.Shared.Return(pcmFloats);
                return;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var s = _streams.GetOrAdd(clientId, _ => new RemoteStream
            {
                LatestAbsoluteIndex  = -1,
                TargetDelayFrames    = _initialTargetDelayFrames,
                LastStarvationTimeMs = now,
                IsBuffering          = true,
                IsActive             = true
            });

            int maxQueue = _maxTargetDelayFrames + 10;
            while (s.FrameQueue.Count >= maxQueue && s.FrameQueue.TryDequeue(out var dropped))
            {
                System.Buffers.ArrayPool<float>.Shared.Return(dropped.pcm);
            }

            s.FrameQueue.Enqueue((absoluteIndex, pcmFloats));
            s.LastActivityTimeMs = now;
            s.IsActive = true;
        }

        private void EnsureStreamInitialized(int clientId, RemoteStream s)
        {
            if (s.Source != null && s.Clip != null) return;

            var go = new GameObject($"VoiceStream_{clientId}");
            go.transform.SetParent(_audioParent, false);

            var source = go.AddComponent<AudioSource>();
            source.spatialBlend = 0f; // 2D (non-spatial) voice
            source.loop         = true;
            source.volume       = 1f;
            source.priority     = 0;  // Highest priority to prevent being stolen by sound effects

            var circularClip = new CircularAudioClip(
                _sampleRate,
                _channels,
                _frameSizeInSamples * _channels,
                _clipFrames / _frameSizeInSamples,
                $"VoiceClip_{clientId}"
            );
            circularClip.Clear();

            source.clip = circularClip.AudioClip;
            source.Pause();

            s.Source = source;
            s.Clip   = circularClip;
        }

        /// <summary>
        /// Drain queued frames into each client's AudioClip ring buffer.
        /// MUST be called from the Unity main thread (e.g. MonoBehaviour.Update).
        /// </summary>
        public void Tick()
        {
            if (_disposed) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int activePlayingCount = 0;
            foreach (var kvp in _streams)
            {
                var st = kvp.Value;
                if (st.IsActive && !st.IsBuffering && st.Source != null && st.Source.isPlaying)
                    activePlayingCount++;
            }
            float speakerVolume = activePlayingCount > 1
                ? Mathf.Clamp(1f / Mathf.Sqrt(activePlayingCount), 0.35f, 1f)
                : 1f;

            foreach (var kvp in _streams)
                {
                    var s = kvp.Value;
                    if (s.Source == null || s.Clip == null)
                    {
                        EnsureStreamInitialized(kvp.Key, s);
                    }
                    if (s.Source != null)
                    {
                        s.Source.volume = speakerVolume;
                    }

                    long idleTime = now - s.LastActivityTimeMs;
                    if (idleTime > 1000) // 1 second timeout
                    {
                        if (s.IsActive)
                        {
                            s.IsActive = false;
                            s.Source.Stop();
                            // Clear clip buffer with silence
                            s.Clip.Clear();
                            s.LatestAbsoluteIndex = -1;
                            s.LastPlayPos = 0;
                            s.IsBuffering = true;
                            // Clear queued frames
                            while (s.FrameQueue.TryDequeue(out var item))
                            {
                                System.Buffers.ArrayPool<float>.Shared.Return(item.pcm);
                            }
                        }
                        continue;
                    }

                    // Dequeue new frames and write them FIRST to get the most up-to-date write position
                    if (!s.IsBuffering)
                    {
                        while (s.FrameQueue.TryDequeue(out var item))
                        {
                            if (s.Clip.Write(item.absoluteIndex, item.pcm) && item.absoluteIndex > s.LatestAbsoluteIndex)
                            {
                                s.LatestAbsoluteIndex = item.absoluteIndex;
                            }
                            System.Buffers.ArrayPool<float>.Shared.Return(item.pcm);
                        }
                    }

                    // Adaptive target delay to absorb network jitter
                    // This provides a stable goalpost for the jitter buffer, preventing erratic pitch shifts.
                    int targetDelay = s.TargetDelayFrames * _frameSizeInSamples;

                    // Playout/Jitter Buffering state management
                    if (s.IsBuffering)
                    {
                        int bufferedInQueue = s.FrameQueue.Count * _frameSizeInSamples;
                        if (bufferedInQueue >= targetDelay)
                        {
                            int playPos = s.Source.timeSamples;
                            s.LastPlayPos = playPos;

                            // Place the first queued frame just 1-2 frames ahead of playPos so the
                            // queued frames themselves fill the targetDelay without doubling latency
                            // or triggering snapThreshold on resume.
                            int queuedFrames = s.FrameQueue.Count;
                            int leadInFrames = Math.Max(1, s.TargetDelayFrames - queuedFrames + 1);
                            int targetWriteSamplePos = (playPos + leadInFrames * _frameSizeInSamples) % _clipFrames;
                            int targetLocalIndex = targetWriteSamplePos / _frameSizeInSamples;

                            if (s.FrameQueue.TryPeek(out var firstItem))
                            {
                                s.Clip.Reset(firstItem.absoluteIndex, targetLocalIndex);
                            }

                            // Drain all accumulated audio frames into the ring buffer
                            while (s.FrameQueue.TryDequeue(out var item))
                            {
                                if (s.Clip.Write(item.absoluteIndex, item.pcm) && item.absoluteIndex > s.LatestAbsoluteIndex)
                                {
                                    s.LatestAbsoluteIndex = item.absoluteIndex;
                                }
                                System.Buffers.ArrayPool<float>.Shared.Return(item.pcm);
                            }

                            s.IsBuffering = false;
                            s.Source.Play();
                            s.Source.pitch = 1.0f;
                        }
                        else
                        {
                            // Keep buffering, do not drain queue or play yet
                            continue;
                        }
                    }

                    if (!s.Source.isPlaying && s.IsActive && !s.IsBuffering)
                    {
                        s.Source.Play();
                        s.LastPlayPos = s.Source.timeSamples;
                    }

                    int playPosVal = s.Source.timeSamples;

                    // Clear audio that has just been played to prevent echoing on packet loss
                    if (s.Source.isPlaying && playPosVal != s.LastPlayPos)
                    {
                        ClearClipWrap(s.Clip.AudioClip, s.LastPlayPos, playPosVal);
                        s.LastPlayPos = playPosVal;
                    }

                    // Calculate currently buffered samples *before* dequeuing new frames
                    int nextLocalIndex = (s.LatestAbsoluteIndex != -1)
                        ? s.Clip.GetNormalizedIndex(s.LatestAbsoluteIndex + 1)
                        : 0;
                    if (nextLocalIndex < 0) nextLocalIndex = 0;
                    int writeSamplePos = nextLocalIndex * _frameSizeInSamples;

                    int buffered = (writeSamplePos - playPosVal + _clipFrames) % _clipFrames;

                    // Starvation detection:
                    // If play position catches up to (or overtakes) the write position, we enter buffering state.
                    bool starved = (buffered < _frameSizeInSamples / 2) || (buffered > _clipFrames - _frameSizeInSamples);
                    if (starved)
                    {
                        // Only treat as network jitter if packets were still arriving recently;
                        // otherwise the sender simply paused via VAD/DTX.
                        long silenceGapMs = now - s.LastActivityTimeMs;
                        if (silenceGapMs < (long)Math.Max(300f, _frameMs * 12f))
                        {
                            s.TargetDelayFrames = Math.Min(s.TargetDelayFrames + _starvationStepFrames, _maxTargetDelayFrames);
                            s.LastStarvationTimeMs = now;
                        }

                        s.Source.Pause();
                        s.IsBuffering = true;
                        s.Clip.Clear();
                        s.LatestAbsoluteIndex = -1;
                        continue;
                    }
                    else
                    {
                        // Slowly recover latency if the network has been stable for 4 seconds
                        if (s.TargetDelayFrames > _minTargetDelayFrames && (now - s.LastStarvationTimeMs) > 4000)
                        {
                            s.TargetDelayFrames--;
                            s.LastStarvationTimeMs = now;
                        }
                    }

                    // Pitch scaling and hard snap thresholds relative to targetDelay
                    int critLowThreshold  = targetDelay - _critLowDeltaFrames * _frameSizeInSamples;
                    int modLowThreshold   = targetDelay - _modLowDeltaFrames * _frameSizeInSamples;
                    int modHighThreshold  = targetDelay + _modHighDeltaFrames * _frameSizeInSamples;
                    int critHighThreshold = targetDelay + _critHighDeltaFrames * _frameSizeInSamples;
                    int snapThreshold     = targetDelay + _snapDeltaFrames * _frameSizeInSamples;

                    // Lag correction (hard snap):
                    // If latency builds up too high (lag > snapThreshold), bring the write pointer back close to the playhead.
                    if (buffered > snapThreshold)
                    {
                        int newWritePos = (playPosVal + targetDelay) % _clipFrames;

                        // Clear the gap between the playhead and the new write pointer with silence
                        ClearClipWrap(s.Clip.AudioClip, playPosVal, newWritePos);

                        // Align the next frame to newWritePos
                        int targetLocalIndex = newWritePos / _frameSizeInSamples;
                        if (s.FrameQueue.TryPeek(out var nextItem))
                        {
                            s.Clip.Reset(nextItem.absoluteIndex, targetLocalIndex);
                        }
                        else if (s.LatestAbsoluteIndex != -1)
                        {
                            s.Clip.Reset(s.LatestAbsoluteIndex + 1, targetLocalIndex);
                        }

                        s.Source.pitch = 1.0f;
                        buffered = targetDelay;
                    }
                    else if (buffered < critLowThreshold)
                    {
                        // Critically low buffer: slow down slightly to allow recovery
                        s.Source.pitch = 0.98f;
                    }
                    else if (buffered < modLowThreshold)
                    {
                        // Moderately low buffer: slow down gently
                        s.Source.pitch = 0.99f;
                    }
                    else if (buffered > critHighThreshold)
                    {
                        // Critically high buffer: speed up slightly to drain latency
                        s.Source.pitch = 1.02f;
                    }
                    else if (buffered > modHighThreshold)
                    {
                        // Moderately high buffer: speed up gently
                        s.Source.pitch = 1.01f;
                    }
                    else
                    {
                        // Ideal buffer range: play at normal speed
                        s.Source.pitch = 1.0f;
                    }
                }
        }

        /// <summary>
        /// Register a new remote speaker. Must be called on the main Unity thread.
        /// </summary>
        public void AddClient(int clientId)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var stream = _streams.GetOrAdd(clientId, _ => new RemoteStream
            {
                LatestAbsoluteIndex  = -1,
                LastActivityTimeMs   = now,
                IsActive             = true,
                LastPlayPos          = 0,
                IsBuffering          = true,
                TargetDelayFrames    = _initialTargetDelayFrames,
                LastStarvationTimeMs = now
            });

            EnsureStreamInitialized(clientId, stream);
            Debug.Log($"[AudioPlaybackManager] Added playback stream for client {clientId}");
        }

        /// <summary>
        /// Reset a remote speaker's ring buffer alignment (e.g. when the sender reconnects and restarts sequence numbers).
        /// Must be called on the main Unity thread.
        /// </summary>
        public void ResetClient(int clientId)
        {
            if (!_streams.TryGetValue(clientId, out var stream)) return;
            if (stream.Source != null) stream.Source.Pause();
            stream.Clip?.Clear();
            stream.LatestAbsoluteIndex = -1;
            stream.LastPlayPos = 0;
            stream.IsBuffering = true;
            while (stream.FrameQueue.TryDequeue(out var item))
            {
                System.Buffers.ArrayPool<float>.Shared.Return(item.pcm);
            }
        }

        /// <summary>
        /// Remove a remote speaker. Must be called on the main Unity thread.
        /// </summary>
        public void RemoveClient(int clientId)
        {
            if (!_streams.TryRemove(clientId, out var stream)) return;
            if (stream.Source != null)
            {
                stream.Source.Stop();
                UnityEngine.Object.Destroy(stream.Source.gameObject);
            }
            if (stream.Clip?.AudioClip != null)
            {
                UnityEngine.Object.Destroy(stream.Clip.AudioClip);
            }
            while (stream.FrameQueue.TryDequeue(out var item))
            {
                System.Buffers.ArrayPool<float>.Shared.Return(item.pcm);
            }
            Debug.Log($"[AudioPlaybackManager] Removed stream for client {clientId}");
        }

        /// <summary>Returns a compact one-line status of active playback streams for diagnostics.</summary>
        public string GetDebugStatus()
        {
            if (_streams.IsEmpty) return "No streams";
            var sb = new System.Text.StringBuilder();
            foreach (var kvp in _streams)
            {
                var s = kvp.Value;
                bool playing = s.Source != null && s.Source.isPlaying;
                int tSamples = s.Source != null ? s.Source.timeSamples : 0;
                int nextLocal = (s.LatestAbsoluteIndex != -1 && s.Clip != null)
                    ? s.Clip.GetNormalizedIndex(s.LatestAbsoluteIndex + 1)
                    : 0;
                if (nextLocal < 0) nextLocal = 0;
                int writePos = nextLocal * _frameSizeInSamples;
                int bufferedSamples = (writePos - tSamples + _clipFrames) % _clipFrames;
                float bufferedMs = bufferedSamples * 1000f / _sampleRate;
                float targetMs = s.TargetDelayFrames * _frameMs;
                if (sb.Length > 0) sb.Append(" | ");
                sb.Append($"#{kvp.Key} play={playing} buf={s.IsBuffering} {bufferedMs:F0}/{targetMs:F0}ms q={s.FrameQueue.Count} ts={tSamples}");
            }
            return sb.ToString();
        }

        public void Dispose()
        {
            _disposed = true;
            foreach (var kvp in _streams)
            {
                kvp.Value.Source?.Stop();
                if (kvp.Value.Source != null)
                    UnityEngine.Object.Destroy(kvp.Value.Source.gameObject);
                if (kvp.Value.Clip?.AudioClip != null)
                    UnityEngine.Object.Destroy(kvp.Value.Clip.AudioClip);
                while (kvp.Value.FrameQueue.TryDequeue(out var item))
                {
                    System.Buffers.ArrayPool<float>.Shared.Return(item.pcm);
                }
            }
            _streams.Clear();
        }
    }
}
