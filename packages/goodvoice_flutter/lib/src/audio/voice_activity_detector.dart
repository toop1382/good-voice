import 'dart:math' as math;
import 'dart:typed_data';

class AdaptiveVoiceActivityDetector {
  static const int preRollFrames = 5;
  static const int fadeTailFrames = 2;
  static const int calibrationFrames = 10;

  final int frameSamples;
  final List<Int16List> _preRollRing;
  final Int16List _fadeScratch;
  int _preRollWriteIdx = 0;
  int _preRollCount = 0;

  double _prevIn = 0.0;
  double _prevOut = 0.0;

  double _noiseFloor = 0.005;
  int _calibratedCount = 0;
  double _calibrationSum = 0.0;
  int _lastSpeechMs = 0;
  int _fadeRemaining = 0;

  double minThreshold;
  double hangoverMs;
  bool isSpeaking = false;
  double lastCleanRms = 0.0;

  double get noiseFloor => _noiseFloor;
  double get currentOpenThreshold => math.max(minThreshold, _noiseFloor * 2.2 + 0.002);

  AdaptiveVoiceActivityDetector({
    required this.frameSamples,
    this.minThreshold = 0.004,
    this.hangoverMs = 450.0,
  })  : _preRollRing = List.generate(preRollFrames, (_) => Int16List(frameSamples)),
        _fadeScratch = Int16List(frameSamples);

  void reset() {
    _prevIn = 0.0;
    _prevOut = 0.0;
    _noiseFloor = 0.005;
    _calibratedCount = 0;
    _calibrationSum = 0.0;
    _preRollWriteIdx = 0;
    _preRollCount = 0;
    _lastSpeechMs = 0;
    _fadeRemaining = 0;
    isSpeaking = false;
    lastCleanRms = 0.0;
  }

  void processFrame(Int16List pcm, int nowMs, void Function(Int16List frame) emitFrame) {
    final len = math.min(pcm.length, frameSamples);
    if (len == 0) return;

    var sumSq = 0.0;
    var prevIn = _prevIn;
    var prevOut = _prevOut;

    for (var i = 0; i < len; i++) {
      final x = pcm[i] / 32768.0;
      final y = x - prevIn + 0.985 * prevOut;
      prevIn = x;
      prevOut = y;
      sumSq += y * y;
    }

    _prevIn = prevIn;
    _prevOut = prevOut;

    final rms = math.sqrt(sumSq / len);
    lastCleanRms = rms;

    if (_calibratedCount < calibrationFrames) {
      _calibrationSum += rms;
      _calibratedCount++;
      _noiseFloor = (_calibrationSum / _calibratedCount).clamp(0.0005, 0.08);
      _pushPreRoll(pcm, len);
      return;
    }

    if (rms < _noiseFloor) {
      _noiseFloor = _noiseFloor * 0.85 + rms * 0.15;
    } else if (!isSpeaking || rms < _noiseFloor * 4.0) {
      final rate = isSpeaking ? 0.015 : 0.01;
      _noiseFloor = _noiseFloor * (1.0 - rate) + rms * rate;
    }
    _noiseFloor = _noiseFloor.clamp(0.0005, 0.08);

    final openThresh = math.max(minThreshold, _noiseFloor * 2.2 + 0.002);
    final closeThresh = math.max(minThreshold * 0.7, _noiseFloor * 1.5 + 0.0012);

    final voiceDetected = isSpeaking ? (rms >= closeThresh) : (rms >= openThresh);

    if (voiceDetected) {
      _lastSpeechMs = nowMs;
      _fadeRemaining = 0;

      if (!isSpeaking) {
        isSpeaking = true;
        final startIdx = (_preRollWriteIdx - _preRollCount + preRollFrames) % preRollFrames;
        for (var i = 0; i < _preRollCount; i++) {
          final idx = (startIdx + i) % preRollFrames;
          emitFrame(_preRollRing[idx]);
        }
        _preRollCount = 0;
      }

      emitFrame(pcm);
      return;
    }

    if (isSpeaking) {
      if (nowMs - _lastSpeechMs <= hangoverMs.round()) {
        emitFrame(pcm);
        return;
      }

      if (_fadeRemaining == 0) {
        _fadeRemaining = fadeTailFrames;
      }

      final startGain = _fadeRemaining / fadeTailFrames;
      final endGain = (_fadeRemaining - 1) / fadeTailFrames;
      for (var i = 0; i < len; i++) {
        final t = i / len;
        final g = startGain + (endGain - startGain) * t;
        _fadeScratch[i] = (pcm[i] * g).round().clamp(-32768, 32767);
      }
      emitFrame(_fadeScratch);

      _fadeRemaining--;
      if (_fadeRemaining <= 0) {
        isSpeaking = false;
      }
      return;
    }

    _pushPreRoll(pcm, len);
  }

  void _pushPreRoll(Int16List pcm, int len) {
    _preRollRing[_preRollWriteIdx].setRange(0, len, pcm);
    _preRollWriteIdx = (_preRollWriteIdx + 1) % preRollFrames;
    if (_preRollCount < preRollFrames) _preRollCount++;
  }
}
