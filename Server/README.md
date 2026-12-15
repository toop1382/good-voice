# GoodVoice Rust Server (`Server`)

An ultra-low-latency, low-memory Rust implementation of the GoodVoice multi-protocol voice chat server (100% wire-compatible with both the Unity `com.goodvoice.voicechat` and Flutter `goodvoice_flutter` clients).

## Features
- **Zero-copy broadcast** using `bytes::Bytes` reference counting across UDP, TCP, and WebSocket.
- **Bounded 12-packet drop-oldest queues** for TCP and WebSocket so slow clients never accumulate audio lag.
- **Lock-free concurrent room & session maps** (`DashMap`).
- **Lightweight embedded web dashboard** (`axum`) on port `5000` with live stats, kick, and room-move controls.
- **Tiny footprint**: ~25 MB Docker image and single-digit MB RAM at idle.

## Run with Docker
```bash
docker build -t goodvoice-rust-server -f Server/Dockerfile Server
docker run --rm -p 50005:50005/udp -p 50006:50006 -p 50007:50007 -p 5000:5000 goodvoice-rust-server
```

## Build Locally (requires Rust 1.80+)
```bash
cd Server
cargo build --release
./target/release/goodvoice-server --udp-port 50005 --tcp-port 50006 --ws-port 50007 --dashboard-port 5000
```

## CLI Flags
- `--udp-port` / `--port` / `-p` (default `50005`)
- `--tcp-port` (default `50006`)
- `--ws-port` (default `50007`)
- `--dashboard-port` (default `5000`)
- `--no-udp`, `--no-tcp`, `--no-ws`, `--no-dashboard`
- `--protocols` / `--proto` (e.g. `udp,tcp,ws`)
