import 'dart:math' as math;
import 'dart:typed_data';

import 'audio_interfaces.dart';
import 'jitter_buffer.dart';

class _RemoteSpeaker {
  final int clientId;
  final VoiceCodecDecoder decoder;
  final AdaptiveJitterBuffer jitterBuffer;
  int? lastSeq;

  _RemoteSpeaker({
    required this.clientId,
    required this.decoder,
    required this.jitterBuffer,
  });

  void dispose() {
    jitterBuffer.reset();
    decoder.dispose();
  }
}

class MultiClientAudioMixer {
  final int sampleRate;
  final int channels;
  final int frameSizeInSamples;
  final VoiceCodecFactory codecFactory;
  final Map<int, _RemoteSpeaker> _speakers = <int, _RemoteSpeaker>{};
  final Int32List _mixAccum;
  final Int16List _mixOut;
  double lastDecodedRms = 0.0;
  int lastDecodedSamples = 0;

  MultiClientAudioMixer({
    required this.sampleRate,
    required this.channels,
    required this.frameSizeInSamples,
    required this.codecFactory,
  })  : _mixAccum = Int32List(frameSizeInSamples * channels),
        _mixOut = Int16List(frameSizeInSamples * channels);

  int get activeSpeakerCount => _speakers.length;
  int get frameMs => (frameSizeInSamples * 1000 / sampleRate).round();

  void enqueueEncodedFrame({
    required int senderId,
    required Uint8List opusData,
    required int sequenceNumber,
    required int nowMs,
  }) {
    final speaker = _speakers.putIfAbsent(
      senderId,
      () => _RemoteSpeaker(
        clientId: senderId,
        decoder: codecFactory.createDecoder(sampleRate: sampleRate, channels: channels),
        jitterBuffer: AdaptiveJitterBuffer(frameMs: math.max(1, frameMs), nowMs: nowMs),
      ),
    );

    // PLC for small sequence gaps (<= 5) before decoding arriving frame
    final prevSeq = speaker.lastSeq;
    if (prevSeq != null && sequenceNumber > prevSeq + 1) {
      final gap = sequenceNumber - prevSeq - 1;
      if (gap <= 5) {
        for (var i = 1; i <= gap; i++) {
          final plcPcm = speaker.decoder.decode(null, frameSizeInSamples);
          if (plcPcm != null && plcPcm.isNotEmpty) {
            speaker.jitterBuffer.push(prevSeq + i, plcPcm, nowMs);
          }
        }
      }
    }

    if (prevSeq == null || prevSeq > sequenceNumber + 50 || sequenceNumber > prevSeq) {
      speaker.lastSeq = sequenceNumber;
    }

    final pcm = speaker.decoder.decode(opusData, frameSizeInSamples);
    if (pcm != null && pcm.isNotEmpty) {
      lastDecodedSamples = pcm.length ~/ channels;
      var sumSq = 0.0;
      for (var i = 0; i < pcm.length; i++) {
        final v = pcm[i] / 32768.0;
        sumSq += v * v;
      }
      lastDecodedRms = math.sqrt(sumSq / pcm.length);
      speaker.jitterBuffer.push(sequenceNumber, pcm, nowMs);
    }
  }

  /// Mixes one frame across all active speakers. Returns null when no speaker has audio ready.
  Int16List? mixNextFrame(int nowMs) {
    if (_speakers.isEmpty) return null;

    _mixAccum.fillRange(0, _mixAccum.length, 0);
    var activeCount = 0;

    for (final speaker in _speakers.values) {
      final frame = speaker.jitterBuffer.popNext(nowMs);
      if (frame == null) continue;

      Int16List? pcm = frame.pcm;
      if (pcm.isEmpty) {
        // Synthesize missing frame via Opus PLC
        pcm = speaker.decoder.decode(null, frameSizeInSamples);
      }
      if (pcm == null || pcm.isEmpty) continue;

      activeCount++;
      final len = math.min(pcm.length, _mixAccum.length);
      for (var i = 0; i < len; i++) {
        _mixAccum[i] += pcm[i];
      }
    }

    if (activeCount == 0) return null;

    final gain = activeCount > 1 ? (1.0 / math.sqrt(activeCount)).clamp(0.35, 1.0) : 1.0;
    for (var i = 0; i < _mixOut.length; i++) {
      final scaled = (_mixAccum[i] * gain).round();
      _mixOut[i] = scaled.clamp(-32768, 32767);
    }
    return _mixOut;
  }

  void removeSpeaker(int clientId) {
    final removed = _speakers.remove(clientId);
    removed?.dispose();
  }

  void pruneInactiveSpeakers(int nowMs, {int timeoutMs = 5000}) {
    final toRemove = <int>[];
    for (final entry in _speakers.entries) {
      if (nowMs - entry.value.jitterBuffer.lastActivityMs > timeoutMs) {
        toRemove.add(entry.key);
      }
    }
    for (final id in toRemove) {
      removeSpeaker(id);
    }
  }

  void clear() {
    for (final s in _speakers.values) {
      s.dispose();
    }
    _speakers.clear();
  }
}
