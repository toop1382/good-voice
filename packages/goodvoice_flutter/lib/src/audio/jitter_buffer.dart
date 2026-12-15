import 'dart:collection';
import 'dart:math' as math;
import 'dart:typed_data';

class JitterFrame {
  final int sequenceNumber;
  final Int16List pcm;

  const JitterFrame(this.sequenceNumber, this.pcm);
}

class AdaptiveJitterBuffer {
  final int frameMs;
  final int minTargetFrames;
  final int initialTargetFrames;
  final int maxTargetFrames;
  final int starvationStepFrames;

  final SplayTreeMap<int, Int16List> _orderedQueue = SplayTreeMap<int, Int16List>();
  bool isBuffering = true;
  int targetDelayFrames;
  int nextPlaySeq = -1;
  int highestSeqReceived = -1;
  int lastActivityMs;
  int lastStarvationMs;

  AdaptiveJitterBuffer({required this.frameMs, required int nowMs})
      : minTargetFrames = math.max(2, (30 / frameMs).ceil()),
        initialTargetFrames = math.max(2, (40 / frameMs).ceil()),
        maxTargetFrames = math.max(4, (400 / frameMs).ceil()),
        starvationStepFrames = math.max(1, (30 / frameMs).ceil()),
        targetDelayFrames = math.max(2, (40 / frameMs).ceil()),
        lastActivityMs = nowMs,
        lastStarvationMs = nowMs;

  int get queuedCount => _orderedQueue.length;

  void push(int seq, Int16List pcm, int nowMs) {
    lastActivityMs = nowMs;

    // Sender reconnected and restarted sequence numbers
    if (highestSeqReceived != -1 && highestSeqReceived > seq + 50) {
      reset();
    }

    if (highestSeqReceived == -1 || seq > highestSeqReceived) {
      highestSeqReceived = seq;
    }

    // Drop frames already past playhead
    if (!isBuffering && nextPlaySeq != -1 && seq < nextPlaySeq) {
      return;
    }

    _orderedQueue[seq] = pcm;

    final maxCap = maxTargetFrames + 10;
    while (_orderedQueue.length > maxCap) {
      final oldestKey = _orderedQueue.firstKey()!;
      _orderedQueue.remove(oldestKey);
      if (!isBuffering && nextPlaySeq != -1 && oldestKey >= nextPlaySeq) {
        nextPlaySeq = oldestKey + 1;
      }
    }
  }

  /// Pop next frame to play. Returns null if still buffering or starved (caller may run PLC).
  JitterFrame? popNext(int nowMs) {
    if (isBuffering) {
      if (_orderedQueue.length < targetDelayFrames) {
        return null;
      }
      isBuffering = false;
      nextPlaySeq = _orderedQueue.firstKey()!;
    }

    if (_orderedQueue.isEmpty) {
      // Starvation: distinguish mid-stream jitter from VAD pause
      final silenceGapMs = nowMs - lastActivityMs;
      if (silenceGapMs < math.max(120, frameMs * 5)) {
        targetDelayFrames = math.min(targetDelayFrames + starvationStepFrames, maxTargetFrames);
        lastStarvationMs = nowMs;
      }
      isBuffering = true;
      nextPlaySeq = -1;
      return null;
    }

    // Slowly recover latency after 4s of stable playback
    if (targetDelayFrames > minTargetFrames && (nowMs - lastStarvationMs) > 4000) {
      targetDelayFrames--;
      lastStarvationMs = nowMs;
    }

    // Snap ahead if queue grew way beyond target delay
    if (_orderedQueue.length > targetDelayFrames + math.max(4, (120 / frameMs).ceil())) {
      while (_orderedQueue.length > targetDelayFrames) {
        _orderedQueue.remove(_orderedQueue.firstKey()!);
      }
      nextPlaySeq = _orderedQueue.firstKey()!;
    }

    if (_orderedQueue.containsKey(nextPlaySeq)) {
      final pcm = _orderedQueue.remove(nextPlaySeq)!;
      final seq = nextPlaySeq;
      nextPlaySeq++;
      return JitterFrame(seq, pcm);
    }

    // Missing frame gap — advance playhead; caller can synthesize PLC
    final missingSeq = nextPlaySeq;
    nextPlaySeq++;
    return JitterFrame(missingSeq, Int16List(0));
  }

  void reset() {
    _orderedQueue.clear();
    isBuffering = true;
    nextPlaySeq = -1;
    highestSeqReceived = -1;
  }
}
