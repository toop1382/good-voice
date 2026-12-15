import 'dart:typed_data';
import 'package:flutter_opus/flutter_opus.dart';

import '../audio/audio_interfaces.dart';

/// Opus VoIP codec factory using `flutter_opus` with `OPUS_APPLICATION_VOIP = 2048`.
class FlutterOpusCodecFactory implements VoiceCodecFactory {
  static const int opusApplicationVoip = 2048;

  @override
  VoiceCodecEncoder createEncoder({required int sampleRate, required int channels}) {
    return _FlutterOpusEncoder(sampleRate: sampleRate, channels: channels);
  }

  @override
  VoiceCodecDecoder createDecoder({required int sampleRate, required int channels}) {
    return _FlutterOpusDecoder(sampleRate: sampleRate, channels: channels);
  }
}

class _FlutterOpusEncoder implements VoiceCodecEncoder {
  final OpusEncoder? _encoder;
  int _bitrate = 24000;

  _FlutterOpusEncoder({required int sampleRate, required int channels})
      : _encoder = OpusEncoder.create(
          sampleRate: sampleRate,
          channels: channels,
          application: FlutterOpusCodecFactory.opusApplicationVoip,
        ) {
    _encoder?.setBitrate(_bitrate);
  }

  @override
  int get bitrate => _bitrate;

  @override
  set bitrate(int value) {
    _bitrate = value;
    _encoder?.setBitrate(value);
  }

  @override
  Uint8List? encode(Int16List pcm, int frameSizeInSamples) {
    return _encoder?.encode(pcm, frameSizeInSamples);
  }

  @override
  void dispose() {
    _encoder?.dispose();
  }
}

class _FlutterOpusDecoder implements VoiceCodecDecoder {
  final OpusDecoder? _decoder;
  final int _channels;

  _FlutterOpusDecoder({required int sampleRate, required int channels})
      : _channels = channels,
        _decoder = OpusDecoder.create(
          sampleRate: sampleRate,
          channels: channels,
        );

  @override
  Int16List? decode(Uint8List? opusData, int frameSizeInSamples, {bool fec = false}) {
    if (opusData == null) {
      return Int16List(frameSizeInSamples * _channels);
    }
    final Uint8List? pcmBytes = _decoder?.decode(opusData, frameSizeInSamples);
    if (pcmBytes == null || pcmBytes.length < 2) {
      return null;
    }
    final aligned = Uint8List.fromList(pcmBytes);
    return aligned.buffer.asInt16List(0, aligned.length ~/ 2);
  }

  @override
  void dispose() {
    _decoder?.dispose();
  }
}
