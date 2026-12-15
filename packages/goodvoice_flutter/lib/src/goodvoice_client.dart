import 'dart:async';
import 'dart:math' as math;
import 'dart:typed_data';

import 'audio/audio_interfaces.dart';
import 'audio/audio_mixer.dart';
import 'audio/voice_activity_detector.dart';
import 'diagnostics/voice_diagnostics.dart';
import 'network/tcp_voice_transport.dart';
import 'network/udp_voice_transport.dart';
import 'network/voice_transport.dart';
import 'network/websocket_voice_transport.dart';
import 'protocol/voice_packet.dart';

enum VoiceConnectionState { disconnected, connecting, connected, inRoom }

class GoodVoiceClient {
  final String host;
  final int? port;
  final VoiceProtocol protocol;
  final int sampleRate;
  final int channels;
  final int frameSizeInSamples;
  final bool enableAdaptiveBitrate;
  final int minBitrate;
  final int maxBitrate;

  final VoiceCodecFactory _codecFactory;
  final PcmAudioCapture? _capture;
  final PcmAudioPlayback? _playback;

  bool enableVad;
  double vadThreshold;
  double vadHangoverMs;
  bool echoSelf;
  bool autoReconnect;

  int _clientId;
  int _roomId = 0;
  String _metadata = '';
  bool _isMuted = false;
  bool _disposed = false;
  VoiceConnectionState _state = VoiceConnectionState.disconnected;

  VoiceTransport? _transport;
  VoiceCodecEncoder? _encoder;
  AdaptiveVoiceActivityDetector? _vad;
  MultiClientAudioMixer? _mixer;
  final VoiceDiagnostics diagnostics = VoiceDiagnostics();

  final List<StreamSubscription<dynamic>> _subs = [];
  StreamSubscription<Int16List>? _captureSub;
  Timer? _mixTimer;
  Timer? _healthTimer;
  int _lastServerActivityMs = 0;

  final _stateCtrl = StreamController<VoiceConnectionState>.broadcast();
  final _userJoinedCtrl = StreamController<UserJoinedEvent>.broadcast();
  final _userLeftCtrl = StreamController<int>.broadcast();
  final _diagnosticsCtrl = StreamController<DiagnosticsSnapshot>.broadcast();
  final _errorCtrl = StreamController<Object>.broadcast();

  GoodVoiceClient({
    required this.host,
    this.port,
    this.protocol = VoiceProtocol.udp,
    int clientId = 0,
    this.sampleRate = 48000,
    this.channels = 1,
    this.frameSizeInSamples = 960,
    this.enableAdaptiveBitrate = true,
    this.minBitrate = 12000,
    this.maxBitrate = 24000,
    this.enableVad = false,
    this.vadThreshold = 0.004,
    this.vadHangoverMs = 450.0,
    this.echoSelf = false,
    this.autoReconnect = true,
    VoiceCodecFactory? codecFactory,
    PcmAudioCapture? capture,
    PcmAudioPlayback? playback,
  })  : _clientId = clientId,
        _codecFactory = codecFactory ?? PcmPassthroughCodecFactory(),
        _capture = capture,
        _playback = playback;

  VoiceConnectionState get state => _state;
  int get clientId => _clientId;
  int get roomId => _roomId;
  bool get isMuted => _isMuted;
  bool get isVadSpeaking => _vad?.isSpeaking ?? false;
  double get vadOpenThreshold => _vad?.currentOpenThreshold ?? vadThreshold;
  double get lastDecodedRms => _mixer?.lastDecodedRms ?? 0.0;
  int get lastDecodedSamples => _mixer?.lastDecodedSamples ?? 0;

  Stream<VoiceConnectionState> get onStateChanged => _stateCtrl.stream;
  Stream<UserJoinedEvent> get onUserJoined => _userJoinedCtrl.stream;
  Stream<int> get onUserLeft => _userLeftCtrl.stream;
  Stream<DiagnosticsSnapshot> get onDiagnostics => _diagnosticsCtrl.stream;
  Stream<Object> get onError => _errorCtrl.stream;

  void setMuted(bool muted) {
    _isMuted = muted;
    if (muted) _vad?.reset();
  }

  void setEchoSelf(bool enabled) {
    echoSelf = enabled;
    if (_transport != null) _transport!.allowSelfEcho = enabled;
  }

  void setVadEnabled(bool enabled) {
    enableVad = enabled;
    if (!enabled) _vad?.reset();
  }

  Future<bool> connect({String metadata = ''}) async {
    if (_disposed || _state != VoiceConnectionState.disconnected) return false;
    _metadata = metadata;
    _setState(VoiceConnectionState.connecting);

    final resolvedPort = port ?? defaultPortForProtocol(protocol);
    final transport = switch (protocol) {
      VoiceProtocol.udp => UdpVoiceTransport(host: host, port: resolvedPort, clientId: _clientId),
      VoiceProtocol.tcp => TcpVoiceTransport(host: host, port: resolvedPort, clientId: _clientId),
      VoiceProtocol.webSocket => WebSocketVoiceTransport(host: host, port: resolvedPort, clientId: _clientId),
    };
    transport.allowSelfEcho = echoSelf;
    _transport = transport;

    _subs.add(transport.onHandshakeAck.listen((rtt) {
      _lastServerActivityMs = nowUnixMs();
      diagnostics.recordRtt(rtt);
    }));

    _subs.add(transport.onHeartbeatAck.listen((rtt) {
      _lastServerActivityMs = nowUnixMs();
      diagnostics.recordRtt(rtt);
    }));

    _subs.add(transport.onRoomJoinAck.listen((ok) {
      _lastServerActivityMs = nowUnixMs();
      if (ok) {
        _setState(_roomId == 0 ? VoiceConnectionState.connected : VoiceConnectionState.inRoom);
      }
    }));

    _subs.add(transport.onUserJoined.listen((evt) {
      if (!_userJoinedCtrl.isClosed) _userJoinedCtrl.add(evt);
    }));

    _subs.add(transport.onUserLeft.listen((id) {
      _mixer?.removeSpeaker(id);
      diagnostics.removeClient(id);
      if (!_userLeftCtrl.isClosed) _userLeftCtrl.add(id);
    }));

    _subs.add(transport.onAudioReceived.listen(_onAudioReceived));

    _subs.add(transport.onDisconnected.listen((_) {
      _handleUnexpectedDisconnect();
    }));

    _lastServerActivityMs = nowUnixMs();
    final ok = await transport.connect(metadata: metadata);
    if (!ok) {
      await _cleanupTransportAndAudio();
      _setState(VoiceConnectionState.disconnected);
      return false;
    }

    _clientId = transport.clientId;
    await _setupAudioPipeline();
    _setState(VoiceConnectionState.connected);
    _startTimers();
    return true;
  }

  Future<void> joinRoom(int roomId, {String? metadata}) async {
    _roomId = roomId;
    if (metadata != null) _metadata = metadata;
    _transport?.joinRoom(roomId, metadata: _metadata);
  }

  Future<void> leaveRoom() => joinRoom(0);

  void sendRawOpusFrame(Uint8List opusData) {
    if (_state != VoiceConnectionState.inRoom || _isMuted) return;
    _transport?.sendAudio(opusData);
    diagnostics.recordBytesSent(opusData.length + VoicePacketHeader.headerSize);
  }

  Future<void> _setupAudioPipeline() async {
    _encoder = _codecFactory.createEncoder(sampleRate: sampleRate, channels: channels)
      ..bitrate = maxBitrate;
    _vad = AdaptiveVoiceActivityDetector(
      frameSamples: frameSizeInSamples * channels,
      minThreshold: vadThreshold,
      hangoverMs: vadHangoverMs,
    );
    _mixer = MultiClientAudioMixer(
      sampleRate: sampleRate,
      channels: channels,
      frameSizeInSamples: frameSizeInSamples,
      codecFactory: _codecFactory,
    );

    if (_playback != null) {
      await _playback.start(sampleRate: sampleRate, channels: channels);
    }

    if (_capture != null) {
      final stream = _capture.start(
        sampleRate: sampleRate,
        channels: channels,
        frameSizeInSamples: frameSizeInSamples,
      );
      _captureSub = stream.listen(
        _onMicFrameCaptured,
        onError: (Object err, StackTrace _) {
          if (!_errorCtrl.isClosed) _errorCtrl.add(err);
        },
      );
    }
  }

  void _onMicFrameCaptured(Int16List pcm) {
    if (_isMuted || _state != VoiceConnectionState.inRoom || _encoder == null || _transport == null) {
      return;
    }
    final now = nowUnixMs();
    if (enableVad && _vad != null) {
      _vad!.minThreshold = vadThreshold;
      _vad!.hangoverMs = vadHangoverMs;
      _vad!.processFrame(pcm, now, _encodeAndSend);
      diagnostics.recordInputRms(_vad!.lastCleanRms);
    } else {
      var sumSq = 0.0;
      for (var i = 0; i < pcm.length; i++) {
        final v = pcm[i] / 32768.0;
        sumSq += v * v;
      }
      diagnostics.recordInputRms(pcm.isEmpty ? 0.0 : math.sqrt(sumSq / pcm.length));
      _encodeAndSend(pcm);
    }
  }

  void _encodeAndSend(Int16List pcm) {
    final encoded = _encoder?.encode(pcm, frameSizeInSamples);
    if (encoded != null && encoded.isNotEmpty) {
      _transport?.sendAudio(encoded);
      diagnostics.recordBytesSent(encoded.length + VoicePacketHeader.headerSize);
    }
  }

  void _onAudioReceived(AudioPacketEvent evt) {
    final now = nowUnixMs();
    _lastServerActivityMs = now;
    diagnostics.recordPacketReceived(
      evt.senderId,
      evt.sequenceNumber,
      evt.opusData.length,
      evt.sendTimestamp,
      now,
    );
    _mixer?.enqueueEncodedFrame(
      senderId: evt.senderId,
      opusData: evt.opusData,
      sequenceNumber: evt.sequenceNumber,
      nowMs: now,
    );
  }

  void _startTimers() {
    final frameMs = math.max(10, (frameSizeInSamples * 1000 / sampleRate).round());
    _mixTimer?.cancel();
    _mixTimer = Timer.periodic(Duration(milliseconds: frameMs), (_) {
      final mixed = _mixer?.mixNextFrame(nowUnixMs());
      if (mixed != null && _playback != null) {
        _playback.feed(mixed);
      }
    });

    _healthTimer?.cancel();
    var ticks = 0;
    _healthTimer = Timer.periodic(const Duration(seconds: 1), (_) {
      final now = nowUnixMs();
      diagnostics.tick(now);
      final snap = diagnostics.snapshot();
      if (!_diagnosticsCtrl.isClosed) _diagnosticsCtrl.add(snap);

      _mixer?.pruneInactiveSpeakers(now);
      _adaptBitrate(snap);

      ticks++;
      if (ticks % 2 == 0) {
        _transport?.sendHeartbeat();
      }
      if (now - _lastServerActivityMs > 6000) {
        _handleUnexpectedDisconnect();
      }
    });
  }

  void _adaptBitrate(DiagnosticsSnapshot snap) {
    if (!enableAdaptiveBitrate || _encoder == null) return;
    final cur = _encoder!.bitrate;
    var next = cur;
    if (snap.packetLossPercent >= 5.0 || snap.avgRttMs >= 200.0 || snap.avgJitterMs >= 40.0) {
      next = math.max(minBitrate, cur - 3000);
    } else if (snap.packetLossPercent < 1.0 && snap.avgRttMs < 120.0 && snap.avgJitterMs < 20.0) {
      next = math.min(maxBitrate, cur + 2000);
    }
    if (next != cur) {
      _encoder!.bitrate = next;
    }
  }

  Future<void> _handleUnexpectedDisconnect() async {
    if (_disposed || _state == VoiceConnectionState.disconnected) return;
    final prevRoom = _roomId;
    await _cleanupTransportAndAudio();
    _setState(VoiceConnectionState.disconnected);

    if (autoReconnect && !_disposed) {
      await Future<void>.delayed(const Duration(seconds: 2));
      if (!_disposed && _state == VoiceConnectionState.disconnected) {
        final ok = await connect(metadata: _metadata);
        if (ok && prevRoom != 0) {
          await joinRoom(prevRoom);
        }
      }
    }
  }

  Future<void> disconnect() async {
    final prevAuto = autoReconnect;
    autoReconnect = false;
    await _cleanupTransportAndAudio();
    _setState(VoiceConnectionState.disconnected);
    autoReconnect = prevAuto;
  }

  Future<void> _cleanupTransportAndAudio() async {
    _mixTimer?.cancel();
    _mixTimer = null;
    _healthTimer?.cancel();
    _healthTimer = null;

    await _captureSub?.cancel();
    _captureSub = null;
    await _capture?.stop();
    await _playback?.stop();

    for (final s in _subs) {
      await s.cancel();
    }
    _subs.clear();

    await _transport?.dispose();
    _transport = null;

    _encoder?.dispose();
    _encoder = null;
    _vad?.reset();
    _vad = null;
    _mixer?.clear();
    _mixer = null;
    diagnostics.reset();
  }

  void _setState(VoiceConnectionState s) {
    _state = s;
    if (!_stateCtrl.isClosed) _stateCtrl.add(s);
  }

  Future<void> dispose() async {
    _disposed = true;
    await disconnect();
    await _capture?.dispose();
    await _playback?.dispose();
    await _stateCtrl.close();
    await _userJoinedCtrl.close();
    await _userLeftCtrl.close();
    await _diagnosticsCtrl.close();
    await _errorCtrl.close();
  }
}
