# GoodVoice Chat (`com.goodvoice.voicechat`)

Low-latency, multi-protocol (**UDP**, **TCP**, **WebSocket**) Opus voice chat package for Unity (**2021.3+** / **Unity 6**).

## Installation via Unity Package Manager (Git URL)

1. Open **Window → Package Manager** in Unity.
2. Click **+** → **Add package from git URL...**
3. Enter:
   ```
   https://github.com/toop1382/good-voice.git?path=/Client/Assets/com.goodvoice.voicechat
   ```
   *(Or pin a branch/tag, e.g. `#master` or `#feat/rust-server`)*

## Quick Start

1. In Unity, click **Tools → GoodVoice → Setup Voice Chat** to create a configured `VoiceSystem` GameObject.
2. Set `ServerHost`, `Protocol` (`UDP` / `TCP` / `WebSocket`), and `RoomId` on `VoiceNetworkManager`.
3. Press **Play** — use the built-in debug HUD (or **F1** for `DiagnosticsUI`) to monitor RTT, jitter, packet loss, and bandwidth.

## Weak-Network & Low-Latency Features

- **Adaptive Jitter Buffer** (`AudioPlaybackManager`): starts at ~40ms and adapts dynamically up to ~400ms on unstable connections.
- **Opus Packet Loss Concealment (PLC)**: synthesizes missing frames (`gap <= 5`) without clicks.
- **Adaptive Bitrate** (`EnableAdaptiveBitrate`, `MinBitrate`–`MaxBitrate`): adjusts Opus bitrate based on packet loss, jitter, and RTT.
- **Voice Activity Detection (VAD)** (`EnableVad`, `VadThreshold`, `VadHangoverMs`): optional silence suppression to save bandwidth.
