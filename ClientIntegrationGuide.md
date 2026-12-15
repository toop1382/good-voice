# GoodVoice — Unity Client Integration Guide

This guide explains how to integrate the **GoodVoice** Unity package (`com.goodvoice.voicechat`) into any Unity project (`2021.3+` or `Unity 6`) and connect it to the GoodVoice Rust server (`Server/`).

> Looking for the package-level reference? See [Client/Assets/com.goodvoice.voicechat/README.md](Client/Assets/com.goodvoice.voicechat/README.md).  
> Looking for the Flutter client? See [packages/goodvoice_flutter/README.md](packages/goodvoice_flutter/README.md).

---

## 1. Install the Unity Package (UPM)

### Via Unity Package Manager (Git URL)
1. Open **Window → Package Manager**.
2. Click **+** → **Add package from git URL...**.
3. Paste:
   ```text
   https://github.com/toop1382/good-voice.git?path=/Client/Assets/com.goodvoice.voicechat
   ```

### Via `Packages/manifest.json`
```json
{
  "dependencies": {
    "com.goodvoice.voicechat": "https://github.com/toop1382/good-voice.git?path=/Client/Assets/com.goodvoice.voicechat"
  }
}
```

### Local Development
If you cloned this repository locally, you can open the `Client/` project directly in Unity or reference `file:../Client/Assets/com.goodvoice.voicechat` from another project's `manifest.json`.

---

## 2. Scene Setup & Inspector Configuration

### Quick Setup
Run **Tools → GoodVoice → Setup Voice Chat** from the Unity menu bar, or attach `Client.Network.VoiceNetworkManager` to an active `GameObject` in your scene.

### Key Inspector Settings (`VoiceNetworkManager`)

1. **Transport**:
   - `Protocol`: `VoiceProtocol.UDP` (recommended), `VoiceProtocol.TCP`, or `VoiceProtocol.WebSocket`.
   - `ServerHost`: Server IPv4 or hostname (default `"127.0.0.1"`). Use your machine's LAN IPv4 (e.g. `192.168.1.50`) when testing from Android/iOS devices.
   - `ServerPort`: Leave at `0` to use the automatic default port for the chosen protocol:
     - **UDP**: `50005`
     - **TCP**: `50006`
     - **WebSocket**: `50007`

2. **Session**:
   - `ClientId`: `0` lets the server assign a unique `ClientId` automatically.
   - `RoomId`: Initial room ID to join after handshake (default `1`).
   - `UserMetadata`: Optional JSON/string metadata shared with other room members via `OnUserJoinedRoom`.
   - `ConnectOnStart`: Connects and joins `RoomId` automatically in `Start()` (default `true`).
   - `AutoAttachDebugUI`: Shows the built-in `VoiceDebugUI` overlay in-game (default `true`; set to `false` for release builds).

3. **Audio**:
   - `SampleRate`: `SamplingFrequency.Frequency_48000` (`48000` Hz).
   - `Channels`: `1` (Mono).
   - `FrameSizeInSamples`: `480` (10 ms frames at 48 kHz; `960` = 20 ms).
   - `MicrophoneDevice`: `""` (OS Default) or a specific device name from `Microphone.devices`.

4. **Weak-Network Optimization**:
   - `EnableAdaptiveBitrate`: `true` — dynamically adjusts Opus bitrate between `MinBitrate` (`12000` bps) and `MaxBitrate` (`24000` bps) based on RTT and packet loss.
   - `EnableVad`: `false` — when `true`, skips transmitting silence while preserving initial speech syllables via a pre-roll buffer, `VadThreshold` (`0.004`), and `VadHangoverMs` (`450`).

5. **Testing & Android Audio**:
   - `EchoSelf`: `false` — set `true` to loop your own audio back through the server for verification.
   - `EnableAndroidAEC` / `EnableAndroidNS` / `EnableAndroidAGC`: all `true` by default for clean mobile voice capture.

---

## 3. Listening to Connection, Room & Presence Events

All events on `VoiceNetworkManager` are automatically dispatched on the **Unity main thread**:

```csharp
using Client.Network;
using UnityEngine;

public class VoiceEventsListener : MonoBehaviour
{
    public VoiceNetworkManager voiceManager;

    private void OnEnable()
    {
        voiceManager.OnConnectSuccess += OnConnected;
        voiceManager.OnConnectionFailed += OnConnectFailed;
        voiceManager.OnDisconnected += OnDisconnected;
        voiceManager.OnJoinRoomSuccess += OnRoomJoined;
        voiceManager.OnJoinRoomFailed += OnRoomJoinFailed;
        voiceManager.OnUserJoinedRoom += OnPeerJoined;
        voiceManager.OnUserLeftRoom += OnPeerLeft;
        voiceManager.OnUserSpeaking += OnPeerSpeaking;
    }

    private void OnDisable()
    {
        voiceManager.OnConnectSuccess -= OnConnected;
        voiceManager.OnConnectionFailed -= OnConnectFailed;
        voiceManager.OnDisconnected -= OnDisconnected;
        voiceManager.OnJoinRoomSuccess -= OnRoomJoined;
        voiceManager.OnJoinRoomFailed -= OnRoomJoinFailed;
        voiceManager.OnUserJoinedRoom -= OnPeerJoined;
        voiceManager.OnUserLeftRoom -= OnPeerLeft;
        voiceManager.OnUserSpeaking -= OnPeerSpeaking;
    }

    private void OnConnected() => Debug.Log($"Connected! Assigned ClientId: {voiceManager.ClientId}");
    private void OnConnectFailed() => Debug.LogWarning("Failed to connect to GoodVoice server.");
    private void OnDisconnected() => Debug.Log("Disconnected from GoodVoice server.");
    private void OnRoomJoined(int roomId) => Debug.Log($"Joined voice room #{roomId}");
    private void OnRoomJoinFailed(int roomId) => Debug.LogWarning($"Could not join room #{roomId}");
    private void OnPeerJoined(int clientId, string metadata) => Debug.Log($"Peer {clientId} joined ({metadata})");
    private void OnPeerLeft(int clientId) => Debug.Log($"Peer {clientId} left");
    private void OnPeerSpeaking(int clientId) => Debug.Log($"Peer {clientId} speaking");
}
```

---

## 4. Runtime Control Methods

### Connect & Join Manually
Set `ConnectOnStart = false` in the Inspector, then call:
```csharp
voiceManager.ServerHost = "192.168.1.50";
voiceManager.RoomId = 42;
voiceManager.UserMetadata = "{\"name\":\"PlayerOne\"}";
await voiceManager.ConnectAndJoinAsync();
```

### Switch Rooms Dynamically
```csharp
voiceManager.JoinRoom(105, "{\"team\":\"blue\"}");
```

### Leave Current Room (Stay Connected)
```csharp
voiceManager.LeaveRoom();
```

### Mute / Unmute Microphone
```csharp
voiceManager.SetMuted(true);
voiceManager.SetMuted(false);
```

### Toggle Self-Echo Testing
```csharp
voiceManager.SetEchoSelf(true);
```

### Switch Microphone Device at Runtime
```csharp
voiceManager.SetMicrophoneDevice(Microphone.devices[0]);
// Or revert to OS default:
voiceManager.SetMicrophoneDevice("");
```

### Switch Transport Protocol at Runtime
```csharp
// Pass 0 (or omit newPort) to use the default port for that protocol (50006 for TCP)
await voiceManager.SwitchProtocolAsync(VoiceProtocol.TCP);
```

### Disconnect Cleanly
```csharp
voiceManager.Disconnect();
```

---

## 5. Multi-Speaker & Cross-Platform Notes

- **Multi-Speaker Mixing**: Every remote `ClientId` in the room is decoded and played through its own independent jitter buffer and `AudioSource`, allowing multiple users to talk at once without clipping or buffer corruption.
- **Cross-Platform Rooms**: Unity (`com.goodvoice.voicechat`) and Flutter (`goodvoice_flutter`) clients share the exact same binary wire protocol and Opus framing, so Unity and Flutter users can talk in the same `RoomId` seamlessly.
