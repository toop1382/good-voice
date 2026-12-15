@echo off
title GoodVoice Rust Server ^& Dashboard
color 0B
echo ==========================================================
echo         LOW-LATENCY VOICE CHAT SERVER (RUST)
echo ==========================================================
echo.
echo  Dashboard URL: http://localhost:5000/
echo.
start "" http://localhost:5000/

where cargo >nul 2>nul
if %ERRORLEVEL% equ 0 (
    cargo run --release --manifest-path Server\Cargo.toml
) else (
    docker compose up --build
)
if %ERRORLEVEL% neq 0 (
    color 0C
    echo.
    echo [ERROR] Failed to start the Rust server. Install Rust/Cargo or Docker.
    echo.
    pause
)
