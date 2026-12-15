import 'dart:async';
import 'dart:io';
import 'dart:typed_data';
import 'package:test/test.dart';
import 'package:goodvoice_flutter/goodvoice_core.dart';

Int16List _toneFrame(int samples, int amplitude) {
  final list = Int16List(samples);
  for (var i = 0; i < samples; i++) {
    list[i] = (i % 2 == 0) ? amplitude : -amplitude;
  }
  return list;
}

void main() {
  group('VoicePacketHeader', () {
    test('serializes and deserializes 28-byte little-endian header', () {
      const h = VoicePacketHeader(
        packetType: PacketType.audio,
        roomId: 42,
        clientId: 100007,
        sequenceNumber: 123456,
        sendTimestamp: 1765800000123,
        payloadLength: 96,
      );
      final pkt = buildPacket(
        packetType: h.packetType,
        roomId: h.roomId,
        clientId: h.clientId,
        sequenceNumber: h.sequenceNumber,
        sendTimestamp: h.sendTimestamp,
        payload: Uint8List(96),
      );
      expect(pkt.length, 28 + 96);
      final decoded = tryDeserializeHeader(pkt);
      expect(decoded, h);
    });

    test('returns null for short buffers', () {
      expect(tryDeserializeHeader(Uint8List(27)), isNull);
    });
  });

  group('AdaptiveVoiceActivityDetector', () {
    test('calibrates ambient noise, preserves pre-roll, and closes after hangover', () {
      final vad = AdaptiveVoiceActivityDetector(
        frameSamples: 480,
        minThreshold: 0.004,
        hangoverMs: 100,
      );
      final emitted = <Int16List>[];
      var now = 1000;

      // 15 silent/low-noise frames (10 calibration + 5 pre-roll)
      final quiet = _toneFrame(480, 50); // ~0.0015 RMS
      for (var i = 0; i < 15; i++) {
        vad.processFrame(quiet, now, emitted.add);
        now += 10;
      }
      expect(vad.isSpeaking, isFalse);
      expect(emitted, isEmpty);

      // 1 loud speech frame -> triggers immediately and emits 5 pre-roll + 1 speech = 6 frames
      final speech = _toneFrame(480, 6000);
      vad.processFrame(speech, now, emitted.add);
      expect(vad.isSpeaking, isTrue);
      expect(emitted.length, 6);

      // Silence past hangover + 2 fade-out frames -> closes gate
      now += 150;
      vad.processFrame(quiet, now, emitted.add);
      expect(vad.isSpeaking, isTrue); // fade frame 1
      now += 10;
      vad.processFrame(quiet, now, emitted.add);
      expect(vad.isSpeaking, isFalse); // fade frame 2 completed
    });
  });

  group('AdaptiveJitterBuffer', () {
    test('reorders out-of-order frames and detects sequence reset', () {
      final jb = AdaptiveJitterBuffer(frameMs: 20, nowMs: 1000);
      jb.push(3, _toneFrame(960, 1000), 1000);
      jb.push(1, _toneFrame(960, 1000), 1010);
      jb.push(2, _toneFrame(960, 1000), 1020);

      final f1 = jb.popNext(1020);
      final f2 = jb.popNext(1040);
      final f3 = jb.popNext(1060);
      expect(f1?.sequenceNumber, 1);
      expect(f2?.sequenceNumber, 2);
      expect(f3?.sequenceNumber, 3);

      // Simulate sender reconnect restarting at seq=1 after seq=100
      jb.push(100, _toneFrame(960, 1000), 2000);
      jb.push(1, _toneFrame(960, 500), 2020);
      jb.push(2, _toneFrame(960, 500), 2040);
      expect(jb.isBuffering, isTrue);
      expect(jb.popNext(2040)?.sequenceNumber, 1);
    });
  });

  group('MultiClientAudioMixer', () {
    test('mixes 3 simultaneous speakers without Int16 overflow', () {
      final mixer = MultiClientAudioMixer(
        sampleRate: 48000,
        channels: 1,
        frameSizeInSamples: 480,
        codecFactory: PcmPassthroughCodecFactory(),
      );
      final loud = _toneFrame(480, 25000);
      final raw = Uint8List.view(loud.buffer, loud.offsetInBytes, loud.lengthInBytes);

      for (final speakerId in [1, 2, 3]) {
        for (var seq = 1; seq <= 4; seq++) {
          mixer.enqueueEncodedFrame(
            senderId: speakerId,
            opusData: raw,
            sequenceNumber: seq,
            nowMs: 1000 + seq * 10,
          );
        }
      }

      final mixed = mixer.mixNextFrame(1040);
      expect(mixed, isNotNull);
      expect(mixed!.length, 480);
      // 3 * 25000 / sqrt(3) ~ 43301 clamped to 32767
      expect(mixed[0], 32767);
      expect(mixed[1], -32768);

      mixer.removeSpeaker(2);
      expect(mixer.activeSpeakerCount, 2);
      mixer.clear();
    });
  });

  group('Live E2E against Rust Server (when GOODVOICE_TEST_HOST is set)', () {
    final testHost = Platform.environment['GOODVOICE_TEST_HOST'];

    for (final proto in [VoiceProtocol.udp, VoiceProtocol.tcp, VoiceProtocol.webSocket]) {
      test('connects, joins room, exchanges presence & audio over ${proto.name}', () async {
        if (testHost == null || testHost.isEmpty) {
          return;
        }

        final c1 = GoodVoiceClient(
          host: testHost,
          protocol: proto,
          frameSizeInSamples: 480,
          autoReconnect: false,
        );
        final c2 = GoodVoiceClient(
          host: testHost,
          protocol: proto,
          frameSizeInSamples: 480,
          autoReconnect: false,
        );

        final joinedCompleter = Completer<UserJoinedEvent>();
        c1.onUserJoined.listen((evt) {
          if (!joinedCompleter.isCompleted) joinedCompleter.complete(evt);
        });

        expect(await c1.connect(metadata: '{"user":"A"}'), isTrue);
        expect(await c2.connect(metadata: '{"user":"B"}'), isTrue);
        expect(c1.clientId, greaterThan(0));
        expect(c2.clientId, greaterThan(0));
        expect(c1.clientId, isNot(equals(c2.clientId)));

        final room = 30000 + proto.index;
        await c1.joinRoom(room);
        await c2.joinRoom(room);

        await Future<void>.delayed(const Duration(milliseconds: 250));
        expect(c1.state, VoiceConnectionState.inRoom);
        expect(c2.state, VoiceConnectionState.inRoom);

        final joinedEvt = await joinedCompleter.future.timeout(const Duration(seconds: 2));
        expect(joinedEvt.clientId, c2.clientId);

        // Send 4 audio frames from c1 -> c2 (enough to pass jitter buffer)
        final payload = Uint8List.fromList(List<int>.generate(60, (i) => i));
        for (var i = 0; i < 4; i++) {
          c1.sendRawOpusFrame(payload);
          await Future<void>.delayed(const Duration(milliseconds: 10));
        }

        await Future<void>.delayed(const Duration(milliseconds: 250));
        expect(c2.lastDecodedSamples, greaterThan(0));

        await c1.dispose();
        await c2.dispose();
      });
    }
  });

  group('GoodVoiceClient error & mute handling', () {
    test('setMuted(true) resets VAD and capture errors route to onError', () async {
      final server = await RawDatagramSocket.bind(InternetAddress.loopbackIPv4, 0);
      addTearDown(server.close);

      // Respond to UDP handshake packet with handshakeAck
      server.listen((event) {
        if (event == RawSocketEvent.read) {
          final dg = server.receive();
          if (dg == null || dg.data.length < VoicePacketHeader.headerSize) return;
          final hdr = tryDeserializeHeader(dg.data);
          if (hdr != null && hdr.packetType == PacketType.handshake) {
            final ack = buildPacket(
              packetType: PacketType.handshake,
              roomId: 0,
              clientId: hdr.clientId == 0 ? 77 : hdr.clientId,
              sequenceNumber: 0,
              sendTimestamp: hdr.sendTimestamp,
              payload: Uint8List(0),
            );
            server.send(ack, dg.address, dg.port);
          }
        }
      });

      final fakeCapture = _FailingCapture();
      final client = GoodVoiceClient(
        host: '127.0.0.1',
        port: server.port,
        protocol: VoiceProtocol.udp,
        enableVad: true,
        autoReconnect: false,
        capture: fakeCapture,
      );

      final errors = <Object>[];
      client.onError.listen(errors.add);

      expect(await client.connect(), isTrue);
      client.setMuted(true);
      expect(client.isMuted, isTrue);
      expect(client.isVadSpeaking, isFalse);

      fakeCapture.emitError(StateError('Microphone permission denied'));
      await Future<void>.delayed(const Duration(milliseconds: 50));
      expect(errors, hasLength(1));
      expect(errors.first, isA<StateError>());

      await client.dispose();
    });
  });
}

class _FailingCapture implements PcmAudioCapture {
  final _ctrl = StreamController<Int16List>.broadcast();

  @override
  Stream<Int16List> start({
    required int sampleRate,
    required int channels,
    required int frameSizeInSamples,
  }) =>
      _ctrl.stream;

  void emitError(Object error) => _ctrl.addError(error);

  @override
  Future<void> stop() async {}

  @override
  Future<void> dispose() => _ctrl.close();
}
