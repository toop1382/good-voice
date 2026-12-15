# GoodVoice — Unity Voice Chat SDK (`com.goodvoice.voicechat`)

Low-latency, Opus-compressed, multi-transport (**UDP**, **TCP**, **WebSocket**) real-time voice chat client for Unity (`2021.3+` / `Unity 6`). Designed to work out of the box on weak networks with **Adaptive Bitrate**, **Adaptive Jitter Buffer + PLC**, **Pre-roll VAD**, and **multi-speaker mixing**.

---

## Table of Contents

1. [Installation (UPM via Git)](#installation-upm-via-git)
2. [Quick Scene Setup](#quick-scene-setup)
3. [Platform Permissions & Build Settings](#platform-permissions--build-settings)
4. [Inspector Reference (`VoiceNetworkManager`)](#inspector-reference-voicenetworkmanager)
5. [Default Server Ports](#default-server-ports)
6. [C# Scripting API & Events](#c-scripting-api--events)
7. [Weak-Network & Audio Tuning](#weak-network--audio-tuning)
8. [Testing Locally (`EchoSelf` & Debug UI)](#testing-locally-echoself--debug-ui)
9. [Troubleshooting](#troubleshooting)

---

## Installation (UPM via Git)

1. Open Unity **Window → Package Manager**.
2. Click **+** → **Add package from git URL...**.
3. Enter:
   ```text
   https://github.com/toop1382/good-voice.git?path=/Client/Assets/com.goodvoice.voicechat
   ```
4. Or add it directly to your project's `Packages/manifest.json`:
   ```json
   {
     "dependencies": {
       "com.goodvoice.voicechat": "https://github.com/toop1382/good-voice.git?path=/Client/Assets/com.goodvoice.voicechat"
     }
   }
   ```

> [!NOTE]
> **No manual Opus or CMake compilation is required.** Precompiled native Opus binaries are already bundled inside `Plugins/` (`UnityOpus.dll` for Windows x64, `unityopus.aar` + `audioinaec.aar` for Android, and `UnityOpus.bundle` for macOS). Just install the UPM package and press Play.

---

## Quick Scene Setup

### Option A — One-Click Menu Setup (Recommended)
1. In the Unity Editor top menu, click **Tools → GoodVoice → Setup Voice Chat**.
2. This creates a `GoodVoiceManager` GameObject with `VoiceNetworkManager` (and attaches the runtime debug overlay if `AutoAttachDebugUI` is enabled).
3. Set **Server Host** (e.g., `127.0.0.1` for local desktop testing, or your LAN IPv4 / public server IP for mobile devices).
4. Press **Play**.

### Option B — Manual Component Setup
1. Create an empty `GameObject` in your scene (e.g. `VoiceManager`).
2. Add the `VoiceNetworkManager` component (`Client.Network.VoiceNetworkManager`).
3. Configure `Protocol`, `ServerHost`, `ServerPort` (`0` = automatic default port), and `RoomId`.

---

## Platform Permissions & Build Settings

### Android
- **Microphone Permission**: Unity automatically adds `android.permission.RECORD_AUDIO` when `Microphone.Start(...)` is referenced, and `VoiceNetworkManager` requests `Permission.Microphone` at runtime before starting capture.
- **LAN / Cleartext Traffic**: If you connect via `WebSocket` (`ws://`) on Android 9+, ensure cleartext traffic is allowed or use `UDP`/`TCP` (binary protocols, unaffected by HTTP cleartext restrictions).
- **Hardware Audio Processing**: `VoiceNetworkManager` enables Android **AEC** (Acoustic Echo Cancellation), **NS** (Noise Suppression), and **AGC** (Automatic Gain Control) by default via `EnableAndroidAEC`, `EnableAndroidNS`, and `EnableAndroidAGC`.

### iOS / macOS
- **iOS**: Set **Microphone Usage Description** (`NSMicrophoneUsageDescription`) in **Project Settings → Player → iOS → Other Settings**.
- **macOS**: Set **Microphone Usage Description** in **Project Settings → Player → macOS** if building with Hardened Runtime.

### Windows / Linux
- No extra manifest is needed. If `MicrophoneDevice` is left empty (`""`), the OS default recording device is used.

---

## Inspector Reference (`VoiceNetworkManager`)

| Section | Field | Default | Description |
| :--- | :--- | :--- | :--- |
| **Transport** | `Protocol` | `VoiceProtocol.UDP` | `UDP` (lowest latency), `TCP`, or `WebSocket`. |
| **Transport** | `ServerHost` | `"127.0.0.1"` | Server IPv4/hostname. Use your PC's LAN IPv4 (e.g. `192.168.1.50`) when testing from Android/iOS. |
| **Transport** | `ServerPort` | `0` | `0` automatically selects the default port for `Protocol` (`50005` UDP, `50006` TCP, `50007` WebSocket). |
| **Session** | `ClientId` | `0` | `0` lets the server auto-assign a unique `ClientId`. Set a positive integer to request a specific ID. |
| **Session** | `RoomId` | `1` | Room ID to join automatically after connecting. |
| **Session** | `UserMetadata` | `"{}"` | Arbitrary string/JSON metadata sent on join and broadcast to other room members. |
| **Session** | `ConnectOnStart` | `true` | Automatically connects and joins `RoomId` in `Start()`. |
| **Session** | `AutoAttachDebugUI` | `true` | Attaches the in-game GoodVoice diagnostics & control panel (`VoiceDebugUI`). Disable in production builds. |
| **Audio** | `SampleRate` | `Frequency_48000` | Capture & Opus sample rate (`48000` Hz recommended). |
| **Audio** | `Channels` | `1` | `1` = Mono (recommended for voice), `2` = Stereo. |
| **Audio** | `FrameSizeInSamples` | `480` | Samples per Opus frame (`480` = 10 ms at 48 kHz; `960` = 20 ms). |
| **Audio** | `MicrophoneDevice` | `""` | Unity microphone device name. Empty string uses the OS default microphone. |
| **Weak-Network Optimization** | `EnableAdaptiveBitrate` | `true` | Dynamically scales Opus bitrate between `MinBitrate` and `MaxBitrate` based on RTT/loss. |
| **Weak-Network Optimization** | `MinBitrate` | `12000` | Minimum Opus bitrate (bps) under packet loss or high latency. |
| **Weak-Network Optimization** | `MaxBitrate` | `24000` | Maximum Opus bitrate (bps) on healthy connections. |
| **Weak-Network Optimization** | `EnableVad` | `false` | Enables client-side Voice Activity Detection (with pre-roll ring buffer so initial syllables are not clipped). |
| **Weak-Network Optimization** | `VadThreshold` | `0.004` | Minimum RMS floor for VAD speech detection. |
| **Weak-Network Optimization** | `VadHangoverMs` | `450` | Time (ms) to keep transmitting after speech drops below threshold. |
| **Testing** | `EchoSelf` | `false` | Asks the server to route your own voice back to you for end-to-end audio testing. |
| **Android Audio Settings** | `EnableAndroidAEC` | `true` | Enables Android hardware Acoustic Echo Cancellation. |
| **Android Audio Settings** | `EnableAndroidNS` | `true` | Enables Android hardware Noise Suppression. |
| **Android Audio Settings** | `EnableAndroidAGC` | `true` | Enables Android hardware Automatic Gain Control. |

---

## Default Server Ports

| Protocol | Default Port (`ServerPort = 0`) | Notes |
| :--- | :---: | :--- |
| **UDP** | `50005` | Recommended for real-time games; lowest latency, no head-of-line blocking. |
| **TCP** | `50006` | Reliable fallback when UDP is blocked by strict NAT/firewalls. |
| **WebSocket** | `50007` | Web-friendly transport (`ws://host:50007`). |

---

## C# Scripting API & Events

All `VoiceNetworkManager` events are marshalled to the **Unity main thread**, so you can safely update UI, `GameObject`s, or avatars inside your listeners.

```csharp
using System;
using Client.Network;
using UnityEngine;

public class GameVoiceController : MonoBehaviour
{
    [SerializeField] private VoiceNetworkManager voice;

    private void OnEnable()
    {
        voice.OnConnectSuccess += HandleConnected;
        voice.OnConnectionFailed += HandleConnectionFailed;
        voice.OnDisconnected += HandleDisconnected;
        voice.OnJoinRoomSuccess += HandleJoinedRoom;
        voice.OnJoinRoomFailed += HandleJoinRoomFailed;
        voice.OnUserJoinedRoom += HandleUserJoined;
        voice.OnUserLeftRoom += HandleUserLeft;
        voice.OnUserSpeaking += HandleUserSpeaking;
    }

    private void OnDisable()
    {
        voice.OnConnectSuccess -= HandleConnected;
        voice.OnConnectionFailed -= HandleConnectionFailed;
        voice.OnDisconnected -= HandleDisconnected;
        voice.OnJoinRoomSuccess -= HandleJoinedRoom;
        voice.OnJoinRoomFailed -= HandleJoinRoomFailed;
        voice.OnUserJoinedRoom -= HandleUserJoined;
        voice.OnUserLeftRoom -= HandleUserLeft;
        voice.OnUserSpeaking -= HandleUserSpeaking;
    }

    public async void ConnectToMatch(string host, int roomId, string playerJson)
    {
        voice.ServerHost = host;
        voice.RoomId = roomId;
        voice.UserMetadata = playerJson;
        await voice.ConnectAndJoinAsync();
    }

    public void ToggleMute(bool muted) => voice.SetMuted(muted);
    public void SwitchRoom(int newRoomId) => voice.JoinRoom(newRoomId, voice.UserMetadata);
    public void Leave() => voice.LeaveRoom();
    public void Disconnect() => voice.Disconnect();

    public async void FallbackToTcp()
    {
        await voice.SwitchProtocolAsync(VoiceProtocol.TCP); // newPort = 0 -> 50006
    }

    private void HandleConnected() => Debug.Log($"Connected as client #{voice.ClientId}");
    private void HandleConnectionFailed() => Debug.LogWarning("Connection failed.");
    private void HandleDisconnected() => Debug.Log("Disconnected from voice server.");
    private void HandleJoinedRoom(int roomId) => Debug.Log($"Joined room {roomId}");
    private void HandleJoinRoomFailed(int roomId) => Debug.LogWarning($"Failed to join room {roomId}");
    private void HandleUserJoined(int clientId, string metadata) => Debug.Log($"User {clientId} joined: {metadata}");
    private void HandleUserLeft(int clientId) => Debug.Log($"User {clientId} left");
    private void HandleUserSpeaking(int clientId) => Debug.Log($"User {clientId} is speaking");
}
```

### Useful Read-Only Properties on `VoiceNetworkManager`
- `CurrentState` (`VoiceNetworkManager.State`: `Disconnected`, `Connecting`, `Connected`, `InRoom`)
- `ActiveProtocol` (`string`)
- `LastRttMs` (`float`)
- `LastDecodedRms` (`float`)
- `LastDecodedSamples` (`int`)
- `RxAudioPackets` (`int`)
- `IsVadSpeaking` (`bool`), `VadNoiseFloor` (`float`), `VadOpenThreshold` (`float`)
- `PlaybackDebugStatus` (`string`)
- `Diagnostics` (`DiagnosticsCollector`)

### Additional Methods
- `SetEchoSelf(bool enabled)` — Toggles server-side echo loopback for testing.
- `SetMicrophoneDevice(string deviceName)` — Switches active microphone at runtime (`""` = OS Default).

---

## Weak-Network & Audio Tuning

- **Adaptive Bitrate (`EnableAdaptiveBitrate = true`)**: Automatically lowers Opus bitrate toward `MinBitrate` (`12000` bps) when packet loss or RTT spikes, and recovers toward `MaxBitrate` (`24000` bps) when the link stabilizes.
- **VAD (`EnableVad`)**: Disabled (`false`) by default for maximum compatibility. When enabled, `VoiceNetworkManager` uses an adaptive noise floor + pre-roll buffer + `VadHangoverMs` (`450` ms) so the first syllable of speech is preserved without clipping.
- **Multi-Speaker Playback**: Each remote `ClientId` gets its own independent jitter buffer and `AudioSource` playback stream, so multiple players speaking simultaneously are mixed cleanly without interfering with each other.

---

## Testing Locally (`EchoSelf` & Debug UI)

1. Start the GoodVoice Rust server (`cargo run --release` inside `Server/`).
2. In Unity, leave `AutoAttachDebugUI = true` and press **Play**.
3. Wait for status **IN ROOM**.
4. Click **ECHO SELF: ON** in the debug panel (or set `EchoSelf = true` in Inspector) and speak into your microphone. You should hear your own voice routed back through the server and see **Rx Audio RMS** & **Tx/Rx kbps** update live.
5. For production builds, set `AutoAttachDebugUI = false` and `EchoSelf = false`.

---

## Troubleshooting

- **Handshake timed out**:
  - Verify the Rust server is running and listening on `50005/udp`, `50006/tcp`, `50007/ws`.
  - If testing on a phone/tablet, `ServerHost` must be your PC's **LAN IPv4** (not `127.0.0.1`), and Windows Firewall must allow inbound traffic on ports `50005-50007`.
- **No audio heard with `EchoSelf = true`**:
  - Check that the Unity Game view **Mute Audio** toggle is **off**.
  - Check **Mic Level** in the debug panel to confirm Unity is receiving input from the selected `MicrophoneDevice`.
- **First syllables clipped when VAD is enabled**:
  - Lower `VadThreshold` slightly (e.g. `0.002`) or increase `VadHangoverMs` (e.g. `600`).
