import '../goodvoice_client.dart';
import '../network/voice_transport.dart';
import 'flutter_audio_io.dart';
import 'flutter_opus_codec.dart';

/// Convenience factory for Flutter apps (wires Opus codec, mic capture, and PCM playback).
GoodVoiceClient createFlutterVoiceClient({
  required String host,
  int? port,
  VoiceProtocol protocol = VoiceProtocol.udp,
  int clientId = 0,
  int sampleRate = 48000,
  int channels = 1,
  int frameSizeInSamples = 960,
  bool enableAdaptiveBitrate = true,
  bool enableVad = false,
  double vadThreshold = 0.004,
  double vadHangoverMs = 450.0,
  bool echoSelf = false,
}) {
  return GoodVoiceClient(
    host: host,
    port: port,
    protocol: protocol,
    clientId: clientId,
    sampleRate: sampleRate,
    channels: channels,
    frameSizeInSamples: frameSizeInSamples,
    enableAdaptiveBitrate: enableAdaptiveBitrate,
    enableVad: enableVad,
    vadThreshold: vadThreshold,
    vadHangoverMs: vadHangoverMs,
    echoSelf: echoSelf,
    codecFactory: FlutterOpusCodecFactory(),
    capture: FlutterRecordCapture(),
    playback: FlutterPcmPlayback(),
  );
}
