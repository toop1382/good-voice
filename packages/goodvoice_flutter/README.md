# GoodVoice Flutter (`goodvoice_flutter`)

Cross-platform (**Android**, **iOS**, **macOS**, **Windows**, **Linux**) real-time voice chat client for Flutter & Dart, wire-compatible with the **GoodVoice Rust server** and **GoodVoice Unity SDK** (`com.goodvoice.voicechat`).

Supports **UDP** (default, lowest latency), **TCP**, and **WebSocket** transports, Opus encoding/decoding, per-speaker adaptive jitter buffers with **PLC** (Packet Loss Concealment), **Adaptive Bitrate**, **Pre-roll VAD**, and **EchoSelf** testing.

---

## Table of Contents

1. [Installation](#installation)
2. [Platform Permissions & Setup](#platform-permissions--setup)
3. [Quick Start (Flutter Widget Example)](#quick-start-flutter-widget-example)
4. [API Reference](#api-reference)
5. [Default Server Ports](#default-server-ports)
6. [Weak-Network Features](#weak-network-features)
7. [Unity ↔ Flutter Cross-Play](#unity--flutter-cross-play)
8. [Running Tests](#running-tests)

---

## Installation

Add `goodvoice_flutter` directly from Git in your Flutter app's `pubspec.yaml`:

```yaml
dependencies:
  goodvoice_flutter:
    git:
      url: https://github.com/toop1382/good-voice.git
      path: packages/goodvoice_flutter
      ref: master
```

Then run:

```bash
flutter pub get
```

### Pure Dart / Headless Usage
If you are writing a pure Dart CLI, bot, or integration test without Flutter UI/audio plugins, import the core library instead:

```dart
import 'package:goodvoice_flutter/goodvoice_core.dart';
```

---

## Platform Permissions & Setup

### Android (`android/app/src/main/AndroidManifest.xml`)
Add microphone and network permissions inside `<manifest>`:

```xml
<uses-permission android:name="android.permission.INTERNET" />
<uses-permission android:name="android.permission.RECORD_AUDIO" />
<uses-permission android:name="android.permission.MODIFY_AUDIO_SETTINGS" />
```

> [!TIP]
> Request runtime microphone permission (e.g., via `permission_handler` or Android's permission prompt) before calling `connect()` on Android 6.0+.

### iOS (`ios/Runner/Info.plist`)
Add `NSMicrophoneUsageDescription`:

```xml
<key>NSMicrophoneUsageDescription</key>
<string>Microphone access is required for real-time voice chat.</string>
```

### macOS (`macos/Runner/DebugProfile.entitlements` & `Release.entitlements` + `Info.plist`)
- Add `NSMicrophoneUsageDescription` to `Info.plist`.
- Enable audio input & network client entitlements:
  ```xml
  <key>com.apple.security.device.audio-input</key>
  <true/>
  <key>com.apple.security.network.client</key>
  <true/>
  ```

---

## Quick Start (Flutter Widget Example)

```dart
import 'dart:async';
import 'package:flutter/material.dart';
import 'package:goodvoice_flutter/goodvoice_flutter.dart';

class VoiceRoomPage extends StatefulWidget {
  const VoiceRoomPage({super.key});

  @override
  State<VoiceRoomPage> createState() => _VoiceRoomPageState();
}

class _VoiceRoomPageState extends State<VoiceRoomPage> {
  late final GoodVoiceClient _voice;
  StreamSubscription<VoiceConnectionState>? _stateSub;
  StreamSubscription<DiagnosticsSnapshot>? _diagSub;
  StreamSubscription<UserJoinedEvent>? _joinSub;
  StreamSubscription<int>? _leftSub;

  VoiceConnectionState _state = VoiceConnectionState.disconnected;
  DiagnosticsSnapshot? _diag;
  bool _muted = false;
  bool _echoSelf = false;
  bool _vad = false;

  @override
  void initState() {
    super.initState();
    _voice = createFlutterVoiceClient(
      host: '192.168.1.50', // Use '127.0.0.1' on desktop or your LAN IPv4 on mobile
      protocol: VoiceProtocol.udp,
      enableAdaptiveBitrate: true,
      enableVad: _vad,
      echoSelf: _echoSelf,
    );

    _stateSub = _voice.onStateChanged.listen((s) => setState(() => _state = s));
    _diagSub = _voice.onDiagnostics.listen((d) => setState(() => _diag = d));
    _joinSub = _voice.onUserJoined.listen((e) {
      debugPrint('Peer ${e.clientId} joined (${e.metadata})');
    });
    _leftSub = _voice.onUserLeft.listen((id) {
      debugPrint('Peer $id left');
    });
  }

  Future<void> _connectAndJoin() async {
    final ok = await _voice.connect(metadata: '{"name":"FlutterUser"}');
    if (ok) {
      await _voice.joinRoom(1, metadata: '{"name":"FlutterUser"}');
    }
  }

  @override
  void dispose() {
    _stateSub?.cancel();
    _diagSub?.cancel();
    _joinSub?.cancel();
    _leftSub?.cancel();
    _voice.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final connected = _state == VoiceConnectionState.inRoom ||
        _state == VoiceConnectionState.connected;

    return Scaffold(
      appBar: AppBar(title: const Text('GoodVoice Flutter')),
      body: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.stretch,
          children: [
            Text('State: ${_state.name} (Client #${_voice.clientId}, Room ${_voice.roomId})'),
            if (_diag != null) ...[
              const SizedBox(height: 8),
              Text(
                'RTT: ${_diag!.rttMs.toStringAsFixed(1)} ms | '
                'Jitter: ${_diag!.avgJitterMs.toStringAsFixed(1)} ms | '
                'Loss: ${_diag!.packetLossPercent.toStringAsFixed(2)}%',
              ),
              Text(
                'Tx: ${_diag!.sendKbps.toStringAsFixed(1)} kbps | '
                'Rx: ${_diag!.recvKbps.toStringAsFixed(1)} kbps',
              ),
            ],
            const SizedBox(height: 16),
            ElevatedButton(
              onPressed: connected ? _voice.disconnect : _connectAndJoin,
              child: Text(connected ? 'Disconnect' : 'Connect & Join Room 1'),
            ),
            SwitchListTile(
              title: const Text('Mute Microphone'),
              value: _muted,
              onChanged: (v) {
                setState(() => _muted = v);
                _voice.setMuted(v);
              },
            ),
            SwitchListTile(
              title: const Text('Echo Self (Loopback Test)'),
              value: _echoSelf,
              onChanged: (v) {
                setState(() => _echoSelf = v);
                _voice.setEchoSelf(v);
              },
            ),
            SwitchListTile(
              title: const Text('VAD (Voice Activity Detection)'),
              value: _vad,
              onChanged: (v) {
                setState(() => _vad = v);
                _voice.setVadEnabled(v);
              },
            ),
          ],
        ),
      ),
    );
  }
}
```

A complete runnable example app is also available in [`example/lib/main.dart`](example/lib/main.dart).

---

## API Reference

### `createFlutterVoiceClient(...)`

Factory function exported by `package:goodvoice_flutter/goodvoice_flutter.dart`:

| Parameter | Type | Default | Description |
| :--- | :--- | :--- | :--- |
| `host` | `String` | *(required)* | Server IPv4 or hostname. |
| `port` | `int?` | `null` | `null` automatically selects `50005` (UDP), `50006` (TCP), or `50007` (WebSocket). |
| `protocol` | `VoiceProtocol` | `VoiceProtocol.udp` | `VoiceProtocol.udp`, `VoiceProtocol.tcp`, or `VoiceProtocol.webSocket`. |
| `clientId` | `int` | `0` | `0` = server auto-assigns a unique `ClientId`. |
| `sampleRate` | `int` | `48000` | Audio capture & Opus sample rate (Hz). |
| `channels` | `int` | `1` | `1` (Mono) or `2` (Stereo). |
| `frameSizeInSamples` | `int` | `960` | Samples per Opus frame (`960` = 20 ms at 48 kHz; `480` = 10 ms). |
| `enableAdaptiveBitrate` | `bool` | `true` | Dynamically adjusts Opus bitrate based on RTT and packet loss. |
| `enableVad` | `bool` | `false` | Enables adaptive VAD with pre-roll ring buffer and hangover. |
| `vadThreshold` | `double` | `0.004` | Minimum RMS floor for VAD speech detection. |
| `vadHangoverMs` | `double` | `450.0` | Hangover duration (ms) after speech stops. |
| `echoSelf` | `bool` | `false` | Routes your own voice back from the server for loopback testing. |

### `GoodVoiceClient` Properties

- `VoiceConnectionState state` — `disconnected`, `connecting`, `connected`, `inRoom`
- `int clientId` — Assigned or configured client ID
- `int roomId` — Current room ID
- `bool isMuted` — Local microphone mute state
- `bool isVadSpeaking` — Current VAD speech state
- `double vadOpenThreshold` — Current adaptive VAD threshold
- `double lastDecodedRms` / `int lastDecodedSamples` — Last decoded playback frame metrics
- `VoiceDiagnostics diagnostics` — Live diagnostics collector

### `GoodVoiceClient` Streams

- `Stream<VoiceConnectionState> onStateChanged`
- `Stream<UserJoinedEvent> onUserJoined` (`int clientId`, `String metadata`)
- `Stream<int> onUserLeft` (`int clientId`)
- `Stream<DiagnosticsSnapshot> onDiagnostics` (`rttMs`, `avgRttMs`, `avgJitterMs`, `packetLossPercent`, `sendKbps`, `recvKbps`, `inputLevelRms`)

### `GoodVoiceClient` Methods

- `Future<bool> connect({String metadata = ''})` — Connects to the server, completes handshake, and starts audio capture/playback.
- `Future<void> joinRoom(int roomId, {String? metadata})` — Joins or switches to `roomId`.
- `Future<void> leaveRoom()` — Leaves the current room while staying connected.
- `void setMuted(bool muted)` — Mutes or unmutes microphone transmission.
- `void setEchoSelf(bool enabled)` — Enables or disables server-side self-echo loopback.
- `void setVadEnabled(bool enabled)` — Enables or disables client-side VAD at runtime.
- `void sendRawOpusFrame(Uint8List opusData)` — Sends a pre-encoded Opus packet directly (useful for headless/bot clients).
- `Future<void> disconnect()` — Stops audio and closes the transport connection.
- `Future<void> dispose()` — Disconnects and releases all streams and native resources.

---

## Default Server Ports

| `VoiceProtocol` | Default Port (`port: null`) | Notes |
| :--- | :---: | :--- |
| `VoiceProtocol.udp` | `50005` | Recommended for real-time voice; lowest latency. |
| `VoiceProtocol.tcp` | `50006` | Reliable fallback behind strict NAT/firewalls. |
| `VoiceProtocol.webSocket` | `50007` | WebSocket transport (`ws://host:50007`). |

---

## Weak-Network Features

- **Adaptive Jitter Buffer + PLC**: Buffers out-of-order packets per speaker and triggers Opus Packet Loss Concealment when frames arrive late or drop.
- **Adaptive Bitrate**: Automatically scales Opus bitrate down under packet loss/high RTT and recovers when the network improves.
- **Pre-Roll VAD**: Buffers recent frames before speech crosses `vadOpenThreshold` so the opening consonant/syllable is never cut off.

---

## Unity ↔ Flutter Cross-Play

`goodvoice_flutter` and Unity `com.goodvoice.voicechat` use the exact same binary wire protocol, Opus framing, and room presence packets. A Flutter client and a Unity client connected to the same server and `roomId` can hear and talk to each other in real time.

---

## Running Tests

Inside `packages/goodvoice_flutter/`:

```bash
dart analyze --fatal-infos
dart test
```

To include live end-to-end **UDP**, **TCP**, and **WebSocket** roundtrip tests against a running GoodVoice Rust server:

```bash
# PowerShell
$env:GOODVOICE_TEST_HOST="127.0.0.1"; dart test
```
