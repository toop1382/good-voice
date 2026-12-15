import 'dart:async';
import 'dart:io';
import 'dart:typed_data';
import 'package:flutter_pcm_sound/flutter_pcm_sound.dart';
import 'package:permission_handler/permission_handler.dart';
import 'package:record/record.dart';

import '../audio/audio_interfaces.dart';

class FlutterRecordCapture implements PcmAudioCapture {
  final AudioRecorder _recorder = AudioRecorder();
  StreamSubscription<Uint8List>? _rawSub;
  StreamController<Int16List>? _frameCtrl;
  final BytesBuilder _accum = BytesBuilder(copy: false);
  int _sessionId = 0;

  @override
  Stream<Int16List> start({
    required int sampleRate,
    required int channels,
    required int frameSizeInSamples,
  }) {
    final session = ++_sessionId;
    _frameCtrl?.close();
    final ctrl = StreamController<Int16List>.broadcast();
    _frameCtrl = ctrl;
    final frameBytes = frameSizeInSamples * channels * 2;

    () async {
      try {
        bool granted;
        if (Platform.isAndroid || Platform.isIOS) {
          try {
            final status = await Permission.microphone.request();
            granted = status.isGranted;
          } catch (_) {
            granted = await _recorder.hasPermission();
          }
        } else {
          granted = await _recorder.hasPermission();
        }

        if (session != _sessionId || ctrl.isClosed) return;
        if (!granted) {
          ctrl.addError(StateError('Microphone permission denied'));
          return;
        }

        final stream = await _recorder.startStream(
          RecordConfig(
            encoder: AudioEncoder.pcm16bits,
            sampleRate: sampleRate,
            numChannels: channels,
            echoCancel: true,
            noiseSuppress: true,
            autoGain: true,
            androidConfig: const AndroidRecordConfig(
              audioSource: AndroidAudioSource.voiceCommunication,
            ),
          ),
        );

        if (session != _sessionId || ctrl.isClosed) {
          try {
            await _recorder.stop();
          } catch (_) {}
          return;
        }

        _rawSub = stream.listen(
          (chunk) {
            if (session != _sessionId || ctrl.isClosed) return;
            _accum.add(chunk);
            if (_accum.length < frameBytes) return;

            final all = _accum.takeBytes();
            var offset = 0;
            while (all.length - offset >= frameBytes) {
              final slice = Uint8List.fromList(all.sublist(offset, offset + frameBytes));
              if (!ctrl.isClosed) {
                ctrl.add(slice.buffer.asInt16List());
              }
              offset += frameBytes;
            }
            if (offset < all.length) {
              _accum.add(Uint8List.sublistView(all, offset));
            }
          },
          onError: (Object error, StackTrace st) {
            if (session == _sessionId && !ctrl.isClosed) {
              ctrl.addError(error, st);
            }
          },
        );
      } catch (e, st) {
        if (session == _sessionId && !ctrl.isClosed) {
          ctrl.addError(e, st);
        }
      }
    }();

    return ctrl.stream;
  }

  @override
  Future<void> stop() async {
    _sessionId++;
    await _rawSub?.cancel();
    _rawSub = null;
    _accum.clear();
    try {
      await _recorder.stop();
    } catch (_) {}
    await _frameCtrl?.close();
    _frameCtrl = null;
  }

  @override
  Future<void> dispose() async {
    await stop();
    await _recorder.dispose();
  }
}

class FlutterPcmPlayback implements PcmAudioPlayback {
  bool _started = false;

  @override
  Future<void> start({required int sampleRate, required int channels}) async {
    if (_started) return;
    await FlutterPcmSound.setup(sampleRate: sampleRate, channelCount: channels);
    await FlutterPcmSound.setFeedThreshold(sampleRate ~/ 10);
    FlutterPcmSound.setFeedCallback((_) {});
    _started = true;
  }

  @override
  void feed(Int16List pcm) {
    if (!_started) return;
    unawaited(FlutterPcmSound.feed(PcmArrayInt16.fromList(pcm)).catchError((_) {}));
  }

  @override
  Future<void> stop() async {
    if (!_started) return;
    _started = false;
    try {
      await FlutterPcmSound.release();
    } catch (_) {}
  }

  @override
  Future<void> dispose() => stop();
}
