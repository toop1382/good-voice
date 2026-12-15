import 'dart:collection';
import 'dart:math' as math;

class DiagnosticsSnapshot {
  final double rttMs;
  final double avgRttMs;
  final double avgJitterMs;
  final double packetLossPercent;
  final double sendKbps;
  final double recvKbps;
  final double inputLevelRms;

  const DiagnosticsSnapshot({
    this.rttMs = 0,
    this.avgRttMs = 0,
    this.avgJitterMs = 0,
    this.packetLossPercent = 0,
    this.sendKbps = 0,
    this.recvKbps = 0,
    this.inputLevelRms = 0,
  });
}

class _RollingPacketLossTracker {
  static const int windowSize = 100;
  int _minSeq = -1;
  int _maxSeq = -1;
  final List<int> _ring = List<int>.filled(windowSize, 0);
  final List<bool> _valid = List<bool>.filled(windowSize, false);

  void record(int seq) {
    if (_minSeq == -1) {
      _minSeq = seq;
      _maxSeq = seq;
      final idx = ((seq % windowSize) + windowSize) % windowSize;
      _ring[idx] = seq;
      _valid[idx] = true;
      return;
    }

    if (seq > _maxSeq) {
      _maxSeq = seq;
      final idx = ((seq % windowSize) + windowSize) % windowSize;
      _ring[idx] = seq;
      _valid[idx] = true;
    } else if (seq > _maxSeq - windowSize && seq >= _minSeq) {
      final idx = ((seq % windowSize) + windowSize) % windowSize;
      _ring[idx] = seq;
      _valid[idx] = true;
    }
  }

  double get lossPercent {
    if (_maxSeq == -1) return 0.0;
    final range = _maxSeq - _minSeq + 1;
    final expected = math.min(range, windowSize);
    final minValid = _maxSeq - windowSize + 1;
    var received = 0;
    for (var i = 0; i < windowSize; i++) {
      if (_valid[i] && _ring[i] >= minValid && _ring[i] <= _maxSeq) {
        received++;
      }
    }
    final lost = math.max(0, expected - received);
    return 100.0 * lost / expected;
  }
}

class _ClientStats {
  final lossTracker = _RollingPacketLossTracker();
  double jitter = 0.0;
  int lastRecvMs = -1;
  int lastSendMs = -1;
}

class VoiceDiagnostics {
  static const int _sampleWindow = 50;

  double _latestRttMs = 0.0;
  final Queue<double> _rttSamples = Queue<double>();
  double _avgRttMs = 0.0;

  final Map<int, _ClientStats> _clients = <int, _ClientStats>{};
  int _bytesSent = 0;
  int _bytesRecv = 0;
  int _lastResetMs;
  double _sendKbps = 0.0;
  double _recvKbps = 0.0;
  double _inputRms = 0.0;

  VoiceDiagnostics() : _lastResetMs = DateTime.now().toUtc().millisecondsSinceEpoch;

  void recordRtt(double rttMs) {
    _latestRttMs = rttMs;
    _rttSamples.addLast(rttMs);
    if (_rttSamples.length > _sampleWindow) {
      _rttSamples.removeFirst();
    }
    var sum = 0.0;
    for (final v in _rttSamples) {
      sum += v;
    }
    _avgRttMs = _rttSamples.isEmpty ? 0.0 : sum / _rttSamples.length;
  }

  void recordPacketReceived(int clientId, int seq, int payloadBytes, int sendTsMs, int nowMs) {
    final s = _clients.putIfAbsent(clientId, () => _ClientStats());
    s.lossTracker.record(seq);
    if (s.lastRecvMs != -1 && s.lastSendMs != -1) {
      final transitCur = nowMs - sendTsMs;
      final transitPrev = s.lastRecvMs - s.lastSendMs;
      final d = (transitCur - transitPrev).abs().toDouble();
      s.jitter = s.jitter + (d - s.jitter) / 16.0;
    }
    s.lastRecvMs = nowMs;
    s.lastSendMs = sendTsMs;
    _bytesRecv += payloadBytes + 28;
  }

  void recordBytesSent(int bytes) => _bytesSent += bytes;
  void recordInputRms(double rms) => _inputRms = rms;
  void removeClient(int clientId) => _clients.remove(clientId);

  void tick(int nowMs) {
    final elapsedSec = (nowMs - _lastResetMs) / 1000.0;
    if (elapsedSec < 0.001) return;
    _sendKbps = (_bytesSent * 8) / elapsedSec / 1000.0;
    _recvKbps = (_bytesRecv * 8) / elapsedSec / 1000.0;
    _bytesSent = 0;
    _bytesRecv = 0;
    _lastResetMs = nowMs;
  }

  DiagnosticsSnapshot snapshot() {
    var lossSum = 0.0;
    var jitterSum = 0.0;
    if (_clients.isNotEmpty) {
      for (final c in _clients.values) {
        lossSum += c.lossTracker.lossPercent;
        jitterSum += c.jitter;
      }
      lossSum /= _clients.length;
      jitterSum /= _clients.length;
    }
    return DiagnosticsSnapshot(
      rttMs: _latestRttMs,
      avgRttMs: _avgRttMs,
      avgJitterMs: jitterSum,
      packetLossPercent: lossSum,
      sendKbps: _sendKbps,
      recvKbps: _recvKbps,
      inputLevelRms: _inputRms,
    );
  }

  void reset() {
    _clients.clear();
    _rttSamples.clear();
    _latestRttMs = 0.0;
    _avgRttMs = 0.0;
    _bytesSent = 0;
    _bytesRecv = 0;
    _sendKbps = 0.0;
    _recvKbps = 0.0;
    _inputRms = 0.0;
    _lastResetMs = DateTime.now().toUtc().millisecondsSinceEpoch;
  }
}
