# GoodVoice

Ultra-low-latency, Opus-compressed, multi-protocol (**UDP**, **TCP**, **WebSocket**) real-time voice chat system with a lightweight **Rust** server and cross-platform **Unity** & **Flutter** clients.

## Key Features

- **Multi-Protocol Transport**: UDP for lowest latency, with TCP and WebSocket fallbacks behind strict NAT/firewalls.
- **Weak-Network Resilience**: Adaptive Opus bitrate, per-speaker adaptive jitter buffer with Packet Loss Concealment (PLC), and pre-roll Voice Activity Detection (VAD).
- **Multi-Speaker Mixing**: Independent jitter buffers and decoders per speaker so multiple users can talk simultaneously.
- **Cross-Platform Rooms**: Unity (`com.goodvoice.voicechat`) and Flutter (`goodvoice_flutter`) clients share the same binary wire protocol and can talk in the same room.
- **Lightweight Rust Server**: Zero-copy broadcast (`bytes::Bytes`), bounded queues, lock-free room maps, and an embedded live web dashboard.

## Default Ports

| Service | Default Port | Notes |
| :--- | :---: | :--- |
| **UDP Voice** | `50005` | Recommended transport for real-time audio |
| **TCP Voice** | `50006` | Reliable fallback when UDP is blocked |
| **WebSocket Voice** | `50007` | WebSocket transport (`ws://host:50007`) |
| **Web Dashboard** | `5000` | Live server stats, room view & moderation |

## Documentation

| Component | Guide |
| :--- | :--- |
| **Rust Server** | [Server/README.md](Server/README.md) |
| **Unity Client (UPM)** | [Client/Assets/com.goodvoice.voicechat/README.md](Client/Assets/com.goodvoice.voicechat/README.md) |
| **Flutter Client** | [packages/goodvoice_flutter/README.md](packages/goodvoice_flutter/README.md) |
