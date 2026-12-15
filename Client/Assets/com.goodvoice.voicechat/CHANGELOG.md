# Changelog

## [1.1.0] - 2026-12-16
### Added
- Adaptive Opus bitrate, optional Voice Activity Detection (VAD), and Opus Packet Loss Concealment (PLC).
- Frame-duration-aware adaptive jitter buffer with multi-speaker gain scaling and clean sequence-reset handling.
- Runtime microphone device selector and `EchoSelf` loopback testing mode in `VoiceChatDebugUI`.
- Full Unity 2021.3–Unity 6 compatibility (`FindFirstObjectByType` guard, iOS `__Internal` Opus P/Invoke).

### Fixed
- Fixed `OpusDecoder.DecodeFrame` overload resolution (`OPUS_BAD_ARG`) and `OpusPcmSoftClip` length handling.
- Fixed `CircularAudioClip` `-1` sentinel collision, `AudioPlaybackManager` memory/ArrayPool leaks, and `AndroidVoiceRecorder` partial reads.
- Separated audio sequence counter from control packets across UDP, TCP, and WebSocket transports.
- Cleaned up native plugin `.meta` platform filters for UPM distribution.

## [1.0.0]
- Initial release with UDP, TCP, WebSocket transports, Opus codec wrapper, and real-time diagnostics.
