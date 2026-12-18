using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Client.Audio;
using Client.Codec;
using Client.Diagnostics;
using UnityEngine;

namespace Client.Network
{
    /// <summary>
    /// Unity MonoBehaviour that drives the full voice chat pipeline.
    /// Supports UDP, TCP, and WebSocket via the IVoiceTransport abstraction.
    ///
    /// Inspector setup:
    ///   1. Set Protocol (UDP / TCP / WebSocket)
    ///   2. Set ServerHost + ServerPort (or leave port = 0 to use the per-protocol default)
    ///   3. Set unique ClientId and RoomId
    ///   4. Attach to a persistent GameObject
    /// </summary>
    public class VoiceNetworkManager : MonoBehaviour
    {
        public enum State { Disconnected, Connecting, Connected, InRoom }

        // ── Inspector ─────────────────────────────────────────────────────
        [Header("Transport")]
        [Tooltip("Voice protocol: UDP (lowest latency), TCP (reliable), WebSocket (browser/WebGL)")]
        public VoiceProtocol Protocol = VoiceProtocol.UDP;

        [Tooltip("Server hostname or IP address")]
        public string ServerHost = "127.0.0.1";

        [Tooltip("Server port. Set to 0 to use the default port for the selected protocol.")]
        public int ServerPort = 0;

        [Header("Session")]
        [Tooltip("Unique numeric client ID for this Unity instance")]
        public int ClientId = 0;
        [Tooltip("Voice room to join on connect")]
        public int RoomId = 1;
        [Tooltip("User metadata to share with others in the room")]
        public string UserMetadata = "{}";
        [Tooltip("Automatically connect and join the room on Start")]
        public bool ConnectOnStart = true;
        [Tooltip("Automatically attach the runtime debug UI (F1 overlay)")]
        public bool AutoAttachDebugUI = true;

        [Header("Audio")]
        public SamplingFrequency SampleRate = SamplingFrequency.Frequency_48000;
        public int Channels = 1;
        [Tooltip("Opus frame size in samples: 960 = 20ms at 48kHz (480 = 10ms)")]
        public int FrameSizeInSamples = 960;
        [Tooltip("Microphone device name (leave empty to use OS Default Microphone)")]
        public string MicrophoneDevice = "";
        [Range(0.5f, 6f)]
        [Tooltip("Software microphone gain applied before encoding (with soft-clipping)")]
        public float MicGain = 1.25f;
        [Range(0.5f, 6f)]
        [Tooltip("Software playback gain applied after decoding (with soft-clipping)")]
        public float PlaybackGain = 1.6f;

        [Header("Weak-Network Optimization")]
        [Tooltip("Automatically adapt Opus bitrate between MinBitrate and MaxBitrate based on packet loss, jitter, and RTT")]
        public bool EnableAdaptiveBitrate = true;
        public int MinBitrate = 20000;
        public int MaxBitrate = 48000;
        [Tooltip("Skip encoding/sending silence frames below VadThreshold")]
        public bool EnableVad = true;
        public float VadThreshold = 0.004f;
        public float VadHangoverMs = 450f;

        [Header("Testing")]
        [Tooltip("Allow hearing your own voice echoed back from the server (for single-client testing)")]
        public bool EchoSelf = false;

        [Header("Android Audio Settings")]
        [Tooltip("Enable Acoustic Echo Cancellation (AEC) on Android (if supported by device)")]
        public bool EnableAndroidAEC = true;
        [Tooltip("Enable Noise Suppression (NS) on Android (if supported by device)")]
        public bool EnableAndroidNS = true;
        [Tooltip("Enable Automatic Gain Control (AGC) on Android (if supported by device)")]
        public bool EnableAndroidAGC = true;

        // ── Public state ──────────────────────────────────────────────────
        private volatile State _currentState = State.Disconnected;
        public State CurrentState
        {
            get => _currentState;
            private set => _currentState = value;
        }
        public float LastRttMs    { get; private set; }
        public float LastDecodedRms { get; private set; }
        public int LastDecodedSamples { get; private set; }
        private int _rxAudioPackets;
        public int RxAudioPackets => Volatile.Read(ref _rxAudioPackets);
        public bool IsVadSpeaking => _vad != null && _vad.IsSpeaking;
        public float VadNoiseFloor => _vad?.NoiseFloor ?? 0f;
        public float VadOpenThreshold => _vad?.CurrentOpenThreshold ?? VadThreshold;
        private long _lastDecodeWarnMs;
        public string ActiveProtocol => _transport?.Protocol ?? "None";
        public string PlaybackDebugStatus => _playback?.GetDebugStatus() ?? "No playback";
        public DiagnosticsCollector Diagnostics => _diagnostics;

        // ── Public Events ──────────────────────────────────────────────────
        public event Action OnConnectSuccess;
        public event Action OnConnectionFailed;
        public event Action OnDisconnected;
        public event Action<int> OnJoinRoomSuccess;
        public event Action<int> OnJoinRoomFailed;
        public event Action<int, string> OnUserJoinedRoom;
        public event Action<int>         OnUserLeftRoom;
        public event Action<int>         OnUserSpeaking;

        // ── Internal ──────────────────────────────────────────────────────
        private IVoiceTransport _transport;
        private IAudioRecorder  _recorder;
        private AudioPlaybackManager _playback;
        private OpusEncoder _encoder;
        private readonly Dictionary<int, OpusDecoder> _decoders = new();
        private readonly Dictionary<int, uint> _lastAudioSeq = new();
        private readonly Dictionary<int, long> _lastReceiveTimeMs = new();
        private readonly Dictionary<int, long> _lastSpeakEventTimeMs = new();
        private readonly List<int> _timedOutClients = new();
        private byte[] _encodeOutputBuf;
        private volatile bool _isMuted;
        private DiagnosticsCollector _diagnostics;
        private long _lastServerHeartbeatTimeMs;
        private VoiceActivityDetector _vad;
        private float _heartbeatTimer;
        private float _diagTickTimer;
        private bool _isDestroyed;
        private bool _micPermissionWarned;

        private readonly object _audioLock = new object();

        private void Awake()
        {
            _encodeOutputBuf = new byte[4000];
            _diagnostics = new DiagnosticsCollector();

            // Ensure UnityMainThreadDispatcher is present in the scene
#if UNITY_2023_1_OR_NEWER
            if (FindFirstObjectByType<UnityMainThreadDispatcher>() == null)
#else
            if (FindObjectOfType<UnityMainThreadDispatcher>() == null)
#endif
            {
                var go = new GameObject("UnityMainThreadDispatcher");
                go.AddComponent<UnityMainThreadDispatcher>();
                Debug.Log("[VoiceNetworkManager] Automatically created UnityMainThreadDispatcher.");
            }

            // Automatically attach the runtime debug UI if configured
            if (AutoAttachDebugUI)
            {
                gameObject.AddComponent<VoiceChatDebugUI>();
            }
        }

        private async void Start()
        {
            if (ConnectOnStart)
            {
                await ConnectAndJoinAsync();
            }
        }

        private void Update()
        {
            // If connected but audio pipeline is not initialized yet, setup now (avoid per-frame retry when Android mic permission is denied)
            if ((CurrentState == State.Connected || CurrentState == State.InRoom) && _recorder == null)
            {
#if UNITY_ANDROID
                if (_playback == null || UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Microphone))
                {
                    SetupAudioPipeline();
                }
#else
                SetupAudioPipeline();
#endif
            }

            // Tick diagnostics once per second to compute bandwidth and adapt bitrate
            _diagTickTimer += Time.deltaTime;
            if (_diagTickTimer >= 1f)
            {
                _diagTickTimer = 0f;
                _diagnostics?.Tick();
                UpdateAdaptiveBitrate();
            }

            // Drain queued decoded PCM frames into AudioClip ring buffers.
            // AudioPlaybackManager.Tick() must run on the Unity main thread.
            _playback?.Tick();

            // Poll microphone fallback recorders (like UnityMicRecorder) on the main thread.
            _recorder?.Tick();

            CheckClientTimeouts();
            CheckConnectionHealth();
        }

        public async Task ConnectAndJoinAsync()
        {
            if (CurrentState != State.Disconnected) return;
            CurrentState = State.Connecting;

            // Resolve port: 0 means use protocol default
            int port = ServerPort > 0 ? ServerPort : VoiceTransportFactory.DefaultPort(Protocol);

            Debug.Log($"[VoiceNetworkManager] Connecting via {Protocol} to {ServerHost}:{port} as client {ClientId}...");

            _transport = VoiceTransportFactory.Create(Protocol, ServerHost, port, ClientId);
            _transport.AllowSelfEcho   = EchoSelf;
            _transport.OnHandshakeAck  += OnHandshakeAck;
            _transport.OnRoomJoinAck   += OnRoomJoinAck;
            _transport.OnAudioReceived += OnAudioReceived;
            _transport.OnDisconnected  += OnDisconnect;
            _transport.OnHeartbeatAck  += OnHeartbeatAck;
            _transport.OnUserJoined    += HandleUserJoined;
            _transport.OnUserLeft      += HandleUserLeft;

            Interlocked.Exchange(ref _lastServerHeartbeatTimeMs, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            _heartbeatTimer = 0f;

            bool ok = await _transport.ConnectAsync(UserMetadata);
            if (!ok)
            {
                UnityMainThreadDispatcher.Enqueue(() =>
                {
                    CurrentState = State.Disconnected;
                    Debug.LogError($"[VoiceNetworkManager] Failed to connect via {Protocol}.");
                    OnConnectionFailed?.Invoke();
                    _ = AutoReconnectAsync();
                });
                return;
            }

            ClientId = _transport.ClientId;
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                lock (_audioLock)
                {
                    CurrentState = State.Connected;
                    SetupAudioPipeline();
                    OnConnectSuccess?.Invoke();
                    _transport.JoinRoom(RoomId, UserMetadata);
                }
            });
        }

        /// <summary>Mute or unmute the local microphone.</summary>
        public void SetMuted(bool muted)
        {
            _isMuted = muted;
            Debug.Log($"[VoiceNetworkManager] Mic {(muted ? "muted" : "unmuted")}.");
        }

        /// <summary>Enable or disable hearing your own echoed voice (requires server echo-self enabled).</summary>
        public void SetEchoSelf(bool enabled)
        {
            EchoSelf = enabled;
            if (_transport != null) _transport.AllowSelfEcho = enabled;
            Debug.Log($"[VoiceNetworkManager] EchoSelf {(enabled ? "enabled" : "disabled")}.");
        }

        /// <summary>Switch microphone device at runtime (empty/null = OS Default).</summary>
        public void SetMicrophoneDevice(string deviceName)
        {
            MicrophoneDevice = deviceName ?? "";
            lock (_audioLock)
            {
                if (_recorder == null) return;
                _recorder.OnAudioFrameCaptured -= OnAudioFrameCaptured;
                _recorder.StopRecording();
                _recorder.Dispose();
                _recorder = AudioRecorderFactory.Create(
                    (int)SampleRate, Channels, FrameSizeInSamples, EnableAndroidAEC, EnableAndroidNS, EnableAndroidAGC,
                    string.IsNullOrEmpty(MicrophoneDevice) ? null : MicrophoneDevice);
                _recorder.OnAudioFrameCaptured += OnAudioFrameCaptured;
                _recorder.StartRecording();
            }
        }

        /// <summary>Switch to a different protocol at runtime (disconnects and reconnects).</summary>
        public async Task SwitchProtocolAsync(VoiceProtocol newProtocol, int newPort = 0)
        {
            Debug.Log($"[VoiceNetworkManager] Switching from {Protocol} to {newProtocol}...");
            TearDown();
            Protocol   = newProtocol;
            ServerPort = newPort;
            await ConnectAndJoinAsync();
        }

        /// <summary>Requests joining a specific room. If disconnected, updates the default RoomId to join on next connection.</summary>
        public void JoinRoom(int roomId, string metadata = null)
        {
            RoomId = roomId;
            if (metadata != null) UserMetadata = metadata;
            if (CurrentState == State.Connected || CurrentState == State.InRoom)
            {
                _transport?.JoinRoom(roomId, UserMetadata);
            }
        }

        /// <summary>Leaves the current room and joins room 0 (a silent/lobby room).</summary>
        public void LeaveRoom()
        {
            if (CurrentState == State.InRoom)
            {
                JoinRoom(0, UserMetadata);
            }
        }

        /// <summary>Disconnects from the server and cleans up the audio pipeline.</summary>
        public void Disconnect()
        {
            TearDown();
        }

        // ── Audio pipeline ────────────────────────────────────────────────
        private void SetupAudioPipeline()
        {
            if (_playback == null)
            {
                _playback = new AudioPlaybackManager((int)SampleRate, Channels, FrameSizeInSamples, transform);
                EnsureAndroidSpeakerphone();
            }

            if (_recorder != null) return; // Already initialized

#if UNITY_ANDROID
            if (!UnityEngine.Android.Permission.HasUserAuthorizedPermission(UnityEngine.Android.Permission.Microphone))
            {
                if (!_micPermissionWarned)
                {
                    _micPermissionWarned = true;
                    Debug.LogWarning("[VoiceNetworkManager] Microphone permission not authorized; running in listen-only mode.");
                }
                return;
            }
#endif

            _encoder = new OpusEncoder(
                SampleRate, (NumChannels)Channels, OpusApplication.VoIP);
            _encoder.Bitrate    = MaxBitrate;
            _encoder.Complexity = 8;
            _encoder.Signal     = OpusSignal.Voice;

            _vad = new VoiceActivityDetector(FrameSizeInSamples * Channels, VadThreshold, VadHangoverMs);

            _recorder = AudioRecorderFactory.Create(
                (int)SampleRate, Channels, FrameSizeInSamples, EnableAndroidAEC, EnableAndroidNS, EnableAndroidAGC,
                string.IsNullOrEmpty(MicrophoneDevice) ? null : MicrophoneDevice);
            _recorder.OnAudioFrameCaptured += OnAudioFrameCaptured;
            _recorder.StartRecording();

            if (!_recorder.IsRecording)
            {
                Debug.LogError("[VoiceNetworkManager] Failed to start voice recording. Cleaning up to retry.");
                _recorder.Dispose();
                _recorder = null;
                _encoder?.Dispose();
                _encoder = null;
                return;
            }

            Debug.Log($"[VoiceNetworkManager] Audio pipeline ready (protocol={Protocol}).");
        }

        // ── Transport callbacks ───────────────────────────────────────────
        private void OnHandshakeAck(double rttMs)
        {
            Interlocked.Exchange(ref _lastServerHeartbeatTimeMs, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            LastRttMs = (float)rttMs;
            _diagnostics?.RecordRtt(rttMs);
            Debug.Log($"[VoiceNetworkManager] [{Protocol}] Handshake ACK — RTT={rttMs:F1}ms");
        }

        private void OnRoomJoinAck(bool success)
        {
            Interlocked.Exchange(ref _lastServerHeartbeatTimeMs, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                if (success)
                {
                    if (RoomId == 0)
                    {
                        CurrentState = State.Connected;
                        Debug.Log($"[VoiceNetworkManager] Left room (joined silent room 0) via {Protocol}.");
                    }
                    else
                    {
                        CurrentState = State.InRoom;
                        Debug.Log($"[VoiceNetworkManager] Joined room {RoomId} via {Protocol}.");
                    }
                    OnJoinRoomSuccess?.Invoke(RoomId);
                }
                else
                {
                    Debug.LogError($"[VoiceNetworkManager] Failed to join room {RoomId}.");
                    OnJoinRoomFailed?.Invoke(RoomId);
                }
            });
        }

        private void OnAudioReceived(int senderId, byte[] opusPacket, int opusLength, uint sequenceNumber, long sendTimestamp)
        {
            OpusDecoder decoder;
            uint prevSeq = 0;
            bool hasPrevSeq = false;
            bool seqReset = false;
            long now = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            lock (_decoders)
            {
                if (!_decoders.TryGetValue(senderId, out decoder))
                {
                    decoder = new OpusDecoder(SampleRate, (NumChannels)Channels);
                    _decoders[senderId] = decoder;
                }

                hasPrevSeq = _lastAudioSeq.TryGetValue(senderId, out prevSeq);
                if (hasPrevSeq && prevSeq > sequenceNumber + 50)
                {
                    // Sender reconnected and restarted sequence numbers
                    seqReset = true;
                    _lastAudioSeq[senderId] = sequenceNumber;
                    hasPrevSeq = false;
                }
                else if (!hasPrevSeq || sequenceNumber > prevSeq)
                {
                    _lastAudioSeq[senderId] = sequenceNumber;
                }

                _lastReceiveTimeMs[senderId] = now;
            }

            if (seqReset)
            {
                UnityMainThreadDispatcher.Enqueue(() => _playback?.ResetClient(senderId));
            }

            Interlocked.Exchange(ref _lastServerHeartbeatTimeMs, now);

            _diagnostics?.RecordPacketReceived(senderId, (long)sequenceNumber, opusLength, sendTimestamp);

            var playback = _playback;

            // Opus Packet Loss Concealment (PLC) for small sequence gaps
            if (hasPrevSeq && sequenceNumber > prevSeq + 1)
            {
                uint gap = sequenceNumber - prevSeq - 1;
                if (gap <= 5)
                {
                    for (uint i = 1; i <= gap; i++)
                    {
                        float[] plcPcm = System.Buffers.ArrayPool<float>.Shared.Rent(FrameSizeInSamples * Channels);
                        int plcDecoded = decoder.DecodeFrame(null, 0, plcPcm, FrameSizeInSamples, 0);
                        if (plcDecoded > 0 && playback != null)
                        {
                            ApplyGainWithSoftClip(plcPcm, plcDecoded * Channels, PlaybackGain);
                            playback.EnqueueAudio(senderId, (int)(prevSeq + i), plcPcm);
                        }
                        else
                        {
                            System.Buffers.ArrayPool<float>.Shared.Return(plcPcm);
                        }
                    }
                }
            }

            float[] pcm = System.Buffers.ArrayPool<float>.Shared.Rent(FrameSizeInSamples * Channels);
            int decoded = decoder.DecodeFrame(opusPacket, opusLength, pcm, FrameSizeInSamples);
            Interlocked.Increment(ref _rxAudioPackets);
            LastDecodedSamples = decoded;
            if (decoded > 0 && playback != null)
            {
                int sampleCount = decoded * Channels;
                ApplyGainWithSoftClip(pcm, sampleCount, PlaybackGain);
                double sumSq = 0;
                for (int i = 0; i < sampleCount; i++)
                {
                    float v = pcm[i];
                    sumSq += v * v;
                }
                LastDecodedRms = (float)Math.Sqrt(sumSq / sampleCount);
                playback.EnqueueAudio(senderId, (int)sequenceNumber, pcm);
            }
            else
            {
                if (decoded <= 0 && now - _lastDecodeWarnMs > 1000)
                {
                    _lastDecodeWarnMs = now;
                    Debug.LogWarning($"[VoiceNetworkManager] Opus decode returned {decoded} (opusLen={opusLength}, frameSize={FrameSizeInSamples})");
                }
                System.Buffers.ArrayPool<float>.Shared.Return(pcm);
            }

            bool shouldFireEvent = false;

            lock (_lastSpeakEventTimeMs)
            {
                if (!_lastSpeakEventTimeMs.TryGetValue(senderId, out long lastSpeak) || now - lastSpeak > 250) // 250ms debounce
                {
                    _lastSpeakEventTimeMs[senderId] = now;
                    shouldFireEvent = true;
                }
            }

            if (shouldFireEvent)
            {
                UnityMainThreadDispatcher.Enqueue(() => {
                    OnUserSpeaking?.Invoke(senderId);
                });
            }
        }

        private void OnDisconnect()
        {
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                bool wasConnected = (CurrentState == State.Connected || CurrentState == State.InRoom);
                Debug.LogWarning($"[VoiceNetworkManager] Disconnected from server ({Protocol}).");
                TearDown(suppressDisconnectEvent: true);
                if (wasConnected && !_isDestroyed)
                {
                    OnDisconnected?.Invoke();
                    _ = AutoReconnectAsync();
                }
            });
        }

        // ── Microphone capture callback (background thread) ───────────────
        private void OnAudioFrameCaptured(float[] pcm)
        {
            lock (_audioLock)
            {
                if (_isMuted || CurrentState != State.InRoom || _encoder == null || _transport == null) return;

                if (EnableVad && _vad != null)
                {
                    _vad.MinThreshold = VadThreshold;
                    _vad.HangoverMs = VadHangoverMs;
                    long nowMs = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    _vad.ProcessFrame(pcm, nowMs, EncodeAndSendFrame);
                    _diagnostics?.RecordInputLevelRms(_vad.LastCleanRms);
                }
                else
                {
                    double sumSq = 0;
                    for (int i = 0; i < pcm.Length; i++)
                    {
                        float s = pcm[i];
                        sumSq += s * s;
                    }
                    float rms = (float)Math.Sqrt(sumSq / pcm.Length);
                    _diagnostics?.RecordInputLevelRms(rms);
                    EncodeAndSendFrame(pcm);
                }
            }
        }

        private float[] _gainScratch;

        private void EncodeAndSendFrame(float[] pcm)
        {
            float[] encodeInput = pcm;
            if (Math.Abs(MicGain - 1f) >= 0.001f && pcm != null && pcm.Length > 0)
            {
                if (_gainScratch == null || _gainScratch.Length < pcm.Length)
                {
                    _gainScratch = new float[pcm.Length];
                }
                Array.Copy(pcm, 0, _gainScratch, 0, pcm.Length);
                ApplyGainWithSoftClip(_gainScratch, pcm.Length, MicGain);
                encodeInput = _gainScratch;
            }

            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            int encodedLen = _encoder.Encode(encodeInput, _encodeOutputBuf);
            double encodeMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            if (encodedLen > 0)
            {
                _diagnostics?.RecordEncodeTime(encodeMs);
                _diagnostics?.RecordBytesSent(encodedLen + 28);
                _transport.SendAudio(_encodeOutputBuf, encodedLen);
            }
        }

        private static void ApplyGainWithSoftClip(float[] pcm, int count, float gain)
        {
            if (Math.Abs(gain - 1f) < 0.001f || pcm == null || count <= 0) return;
            int limit = Math.Min(count, pcm.Length);
            for (int i = 0; i < limit; i++)
            {
                float v = pcm[i] * gain;
                float av = Math.Abs(v);
                if (av > 0.85f)
                {
                    pcm[i] = Math.Sign(v) * (0.85f + 0.15f * (float)Math.Tanh((av - 0.85f) / 0.15f));
                }
                else
                {
                    pcm[i] = v;
                }
            }
        }

        private static void EnsureAndroidSpeakerphone()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                if (activity == null) return;
                using var audioManager = activity.Call<AndroidJavaObject>("getSystemService", "audio");
                if (audioManager == null) return;

                bool wired = audioManager.Call<bool>("isWiredHeadsetOn");
                bool btA2dp = audioManager.Call<bool>("isBluetoothA2dpOn");
                bool btSco = audioManager.Call<bool>("isBluetoothScoOn");
                if (!wired && !btA2dp && !btSco)
                {
                    audioManager.Call("setSpeakerphoneOn", true);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[VoiceNetworkManager] Could not set Android speakerphone: {ex.Message}");
            }
#endif
        }

        // ── Cleanup ───────────────────────────────────────────────────────
        private void TearDown(bool suppressDisconnectEvent = false)
        {
            lock (_audioLock)
            {
                bool wasConnected = (CurrentState == State.Connected || CurrentState == State.InRoom);
                CurrentState = State.Disconnected;
                _recorder?.StopRecording();
                _recorder?.Dispose();
                _recorder = null;
                _encoder?.Dispose();
                _encoder = null;
                
                lock (_decoders)
                {
                    foreach (var d in _decoders.Values) d?.Dispose();
                    _decoders.Clear();
                    _lastAudioSeq.Clear();
                    _lastReceiveTimeMs.Clear();
                }

                lock (_lastSpeakEventTimeMs)
                {
                    _lastSpeakEventTimeMs.Clear();
                }

                if (_transport != null)
                {
                    _transport.OnHandshakeAck  -= OnHandshakeAck;
                    _transport.OnRoomJoinAck   -= OnRoomJoinAck;
                    _transport.OnAudioReceived -= OnAudioReceived;
                    _transport.OnDisconnected  -= OnDisconnect;
                    _transport.OnHeartbeatAck  -= OnHeartbeatAck;
                    _transport.OnUserJoined    -= HandleUserJoined;
                    _transport.OnUserLeft      -= HandleUserLeft;
                    _transport.Dispose();
                    _transport = null;
                }

                _playback?.Dispose();
                _playback = null;
                _vad?.Reset();
                _vad = null;
                _diagnostics?.Reset();

                if (!suppressDisconnectEvent && wasConnected && !_isDestroyed)
                {
                    UnityMainThreadDispatcher.Enqueue(() => OnDisconnected?.Invoke());
                }
            }
        }

        private void OnDestroy()
        {
            _isDestroyed = true;
            TearDown();
        }

        private void HandleUserJoined(int clientId, string metadata)
        {
            UnityMainThreadDispatcher.Enqueue(() => OnUserJoinedRoom?.Invoke(clientId, metadata));
        }

        private void HandleUserLeft(int clientId)
        {
            UnityMainThreadDispatcher.Enqueue(() =>
            {
                RemoveRemoteClientResources(clientId);
                OnUserLeftRoom?.Invoke(clientId);
            });
        }

        private void RemoveRemoteClientResources(int clientId)
        {
            lock (_decoders)
            {
                if (_decoders.TryGetValue(clientId, out var decoder))
                {
                    decoder?.Dispose();
                    _decoders.Remove(clientId);
                }
                _lastAudioSeq.Remove(clientId);
                _lastReceiveTimeMs.Remove(clientId);
            }

            lock (_lastSpeakEventTimeMs)
            {
                _lastSpeakEventTimeMs.Remove(clientId);
            }

            _playback?.RemoveClient(clientId);
            _diagnostics?.RemoveClient(clientId);
        }

        private void UpdateAdaptiveBitrate()
        {
            if (!EnableAdaptiveBitrate || _encoder == null || _diagnostics == null) return;

            float loss = _diagnostics.PacketLossPercent;
            double jitter = _diagnostics.AverageJitterMs;
            int currentBitrate = _encoder.Bitrate;
            if (currentBitrate <= 0) currentBitrate = MaxBitrate;

            int targetBitrate = currentBitrate;
            if (loss >= 5f || LastRttMs >= 200f || jitter >= 40.0)
            {
                targetBitrate = Math.Max(MinBitrate, currentBitrate - 3000);
            }
            else if (loss < 1f && LastRttMs < 120f && jitter < 20.0)
            {
                targetBitrate = Math.Min(MaxBitrate, currentBitrate + 2000);
            }

            if (targetBitrate != currentBitrate)
            {
                _encoder.Bitrate = targetBitrate;
            }
        }

        private void OnHeartbeatAck(double rttMs)
        {
            Interlocked.Exchange(ref _lastServerHeartbeatTimeMs, System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            LastRttMs = (float)rttMs;
            _diagnostics?.RecordRtt(rttMs);
        }

        private void CheckClientTimeouts()
        {
            if (CurrentState == State.Disconnected || _playback == null) return;

            long now = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _timedOutClients.Clear();

            lock (_decoders)
            {
                foreach (var kvp in _lastReceiveTimeMs)
                {
                    if (now - kvp.Value > 5000) // 5 seconds threshold
                    {
                        _timedOutClients.Add(kvp.Key);
                    }
                }

                foreach (int clientId in _timedOutClients)
                {
                    if (_decoders.TryGetValue(clientId, out var decoder))
                    {
                        decoder?.Dispose();
                        _decoders.Remove(clientId);
                    }
                    _lastAudioSeq.Remove(clientId);
                    _lastReceiveTimeMs.Remove(clientId);

                    _playback?.RemoveClient(clientId);
                    _diagnostics?.RemoveClient(clientId);
                }
            }

            lock (_lastSpeakEventTimeMs)
            {
                foreach (int clientId in _timedOutClients)
                {
                    _lastSpeakEventTimeMs.Remove(clientId);
                }
            }
        }

        private void CheckConnectionHealth()
        {
            if (CurrentState != State.InRoom && CurrentState != State.Connected) return;

            // Send heartbeat every 2 seconds
            _heartbeatTimer += Time.deltaTime;
            if (_heartbeatTimer >= 2f)
            {
                _heartbeatTimer = 0f;
                _transport?.SendHeartbeat();
            }

            // Check server activity timeout
            long now = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now - Interlocked.Read(ref _lastServerHeartbeatTimeMs) > 6000) // 6 seconds server timeout
            {
                Debug.LogWarning($"[VoiceNetworkManager] Server connection timed out. Attempting reconnection...");
                TearDown();
                _ = AutoReconnectAsync();
            }
        }

        private async Task AutoReconnectAsync()
        {
            await Task.Delay(2000);
            if (_isDestroyed) return;
            if (CurrentState == State.Disconnected)
            {
                Debug.Log("[VoiceNetworkManager] Reconnecting...");
                await ConnectAndJoinAsync();
            }
        }
    }
}
