import 'dart:typed_data';

abstract class VoiceCodecEncoder {
  int get bitrate;
  set bitrate(int value);
  Uint8List? encode(Int16List pcm, int frameSizeInSamples);
  void dispose();
}

abstract class VoiceCodecDecoder {
  Int16List? decode(Uint8List? opusData, int frameSizeInSamples, {bool fec = false});
  void dispose();
}

abstract class VoiceCodecFactory {
  VoiceCodecEncoder createEncoder({required int sampleRate, required int channels});
  VoiceCodecDecoder createDecoder({required int sampleRate, required int channels});
}

abstract class PcmAudioCapture {
  Stream<Int16List> start({required int sampleRate, required int channels, required int frameSizeInSamples});
  Future<void> stop();
  Future<void> dispose();
}

abstract class PcmAudioPlayback {
  Future<void> start({required int sampleRate, required int channels});
  void feed(Int16List pcm);
  Future<void> stop();
  Future<void> dispose();
}

/// Raw PCM16 passthrough codec for pure-Dart unit/integration testing without native libopus.
class PcmPassthroughCodecFactory implements VoiceCodecFactory {
  @override
  VoiceCodecEncoder createEncoder({required int sampleRate, required int channels}) =>
      _PassthroughEncoder();

  @override
  VoiceCodecDecoder createDecoder({required int sampleRate, required int channels}) =>
      _PassthroughDecoder();
}

class _PassthroughEncoder implements VoiceCodecEncoder {
  @override
  int bitrate = 24000;

  @override
  Uint8List? encode(Int16List pcm, int frameSizeInSamples) {
    return Uint8List.fromList(pcm.buffer.asUint8List(pcm.offsetInBytes, pcm.lengthInBytes));
  }

  @override
  void dispose() {}
}

class _PassthroughDecoder implements VoiceCodecDecoder {
  @override
  Int16List? decode(Uint8List? opusData, int frameSizeInSamples, {bool fec = false}) {
    if (opusData == null) {
      return Int16List(frameSizeInSamples);
    }
    final copy = Uint8List.fromList(opusData);
    return copy.buffer.asInt16List(0, copy.lengthInBytes ~/ 2);
  }

  @override
  void dispose() {}
}
