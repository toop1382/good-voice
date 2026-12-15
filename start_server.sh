#!/bin/bash

# GoodVoice Rust Server & Dashboard Start Script for Linux/macOS

echo "=========================================================="
echo "        LOW-LATENCY VOICE CHAT SERVER (RUST)"
echo "=========================================================="
echo ""
echo " Dashboard URL: http://localhost:5000/"
echo ""

if command -v cargo >/dev/null 2>&1; then
    cargo run --release --manifest-path Server/Cargo.toml
else
    docker compose up --build
fi
