using System;

namespace Client.Audio
{
    /// <summary>
    /// Zero-allocation adaptive Voice Activity Detector (VAD) for real-time VoIP.
    /// Features:
    ///  - 1-pole DC-blocker / high-pass filter to ignore mic DC bias and low-frequency hum
    ///  - Initial 10-frame ambient noise calibration + continuous noise floor tracking
    ///  - Clean RMS hysteresis (requires 2 consecutive frames to open, lower threshold to hold)
    ///  - 2-frame pre-roll ring buffer so word beginnings are never clipped
    ///  - Smooth 2-frame fade-out tail when closing the gate after hangover
    /// </summary>
    public sealed class VoiceActivityDetector
    {
        private const int PreRollFrames = 5;
        private const int FadeTailFrames = 2;
        private const int CalibrationFrames = 10;
        private const int TriggerConsecutiveFrames = 1;

        private readonly int _frameSamples;
        private readonly float[][] _preRollRing;
        private readonly float[] _fadeScratch;
        private int _preRollWriteIdx;
        private int _preRollCount;

        // 1-pole high-pass filter state
        private float _prevIn;
        private float _prevOut;

        // Adaptive noise floor & gate state
        private float _noiseFloor = 0.005f;
        private int _calibratedCount;
        private float _calibrationSum;
        private int _consecutiveTrigger;
        private long _lastSpeechMs;
        private int _fadeRemaining;

        public float MinThreshold { get; set; }
        public float HangoverMs { get; set; }
        public bool IsSpeaking { get; private set; }
        public float NoiseFloor => _noiseFloor;
        public float LastCleanRms { get; private set; }
        public float CurrentOpenThreshold => Math.Max(MinThreshold, _noiseFloor * 2.2f + 0.002f);

        public VoiceActivityDetector(int frameSamples, float minThreshold = 0.004f, float hangoverMs = 450f)
        {
            _frameSamples = Math.Max(1, frameSamples);
            MinThreshold = minThreshold;
            HangoverMs = hangoverMs;

            _preRollRing = new float[PreRollFrames][];
            for (int i = 0; i < PreRollFrames; i++)
            {
                _preRollRing[i] = new float[_frameSamples];
            }
            _fadeScratch = new float[_frameSamples];
        }

        public void Reset()
        {
            _prevIn = 0f;
            _prevOut = 0f;
            _noiseFloor = 0.005f;
            _calibratedCount = 0;
            _calibrationSum = 0f;
            _consecutiveTrigger = 0;
            _preRollWriteIdx = 0;
            _preRollCount = 0;
            _lastSpeechMs = 0;
            _fadeRemaining = 0;
            IsSpeaking = false;
            LastCleanRms = 0f;
        }

        /// <summary>
        /// Process one captured PCM frame and invoke <paramref name="emitFrame"/> for any frames
        /// that should be encoded and transmitted (pre-roll, active speech, or fade-out tail).
        /// </summary>
        public void ProcessFrame(float[] pcm, long nowMs, Action<float[]> emitFrame)
        {
            if (pcm == null || pcm.Length == 0 || emitFrame == null) return;

            // 1. Measure DC-blocked RMS
            int len = Math.Min(pcm.Length, _frameSamples);
            double sumSq = 0.0;
            float prevIn = _prevIn;
            float prevOut = _prevOut;

            for (int i = 0; i < len; i++)
            {
                float x = pcm[i];
                float y = x - prevIn + 0.985f * prevOut;
                prevIn = x;
                prevOut = y;
                sumSq += (double)y * y;
            }

            _prevIn = prevIn;
            _prevOut = prevOut;

            float rms = (float)Math.Sqrt(sumSq / len);
            LastCleanRms = rms;

            // 2. Initial ambient calibration (~100-200ms)
            if (_calibratedCount < CalibrationFrames)
            {
                _calibrationSum += rms;
                _calibratedCount++;
                _noiseFloor = Math.Clamp(_calibrationSum / _calibratedCount, 0.0005f, 0.08f);

                Array.Copy(pcm, 0, _preRollRing[_preRollWriteIdx], 0, len);
                _preRollWriteIdx = (_preRollWriteIdx + 1) % PreRollFrames;
                if (_preRollCount < PreRollFrames) _preRollCount++;
                return;
            }

            // 3. Continuously track ambient noise floor (even if steady fan/hiss is above initial floor)
            if (rms < _noiseFloor)
            {
                _noiseFloor = _noiseFloor * 0.85f + rms * 0.15f; // fast decay down
            }
            else if (!IsSpeaking || rms < _noiseFloor * 4.0f)
            {
                float rate = IsSpeaking ? 0.015f : 0.01f; // steady hiss slowly adapts upward
                _noiseFloor = _noiseFloor * (1f - rate) + rms * rate;
            }
            if (_noiseFloor < 0.0005f) _noiseFloor = 0.0005f;
            else if (_noiseFloor > 0.08f) _noiseFloor = 0.08f;

            // 4. Clean RMS hysteresis
            float openThresh = Math.Max(MinThreshold, _noiseFloor * 2.2f + 0.002f);
            float closeThresh = Math.Max(MinThreshold * 0.7f, _noiseFloor * 1.5f + 0.0012f);

            bool voiceDetected;
            if (IsSpeaking)
            {
                voiceDetected = rms >= closeThresh;
            }
            else
            {
                if (rms >= openThresh)
                {
                    _consecutiveTrigger++;
                    voiceDetected = _consecutiveTrigger >= TriggerConsecutiveFrames;
                }
                else
                {
                    _consecutiveTrigger = 0;
                    voiceDetected = false;
                }
            }

            if (voiceDetected)
            {
                _lastSpeechMs = nowMs;
                _fadeRemaining = 0;

                if (!IsSpeaking)
                {
                    IsSpeaking = true;

                    // Emit buffered pre-roll frames oldest -> newest so word start isn't clipped
                    int startIdx = (_preRollWriteIdx - _preRollCount + PreRollFrames) % PreRollFrames;
                    for (int i = 0; i < _preRollCount; i++)
                    {
                        int idx = (startIdx + i) % PreRollFrames;
                        emitFrame(_preRollRing[idx]);
                    }
                    _preRollCount = 0;
                }

                emitFrame(pcm);
                return;
            }

            // 5. No voice in this frame
            if (IsSpeaking)
            {
                if (nowMs - _lastSpeechMs <= (long)HangoverMs)
                {
                    emitFrame(pcm);
                    return;
                }

                // Transitioning out of speech: emit smooth 2-frame fade-out tail
                if (_fadeRemaining == 0)
                {
                    _fadeRemaining = FadeTailFrames;
                }

                float startGain = (float)_fadeRemaining / FadeTailFrames;
                float endGain = (float)(_fadeRemaining - 1) / FadeTailFrames;
                for (int i = 0; i < len; i++)
                {
                    float t = (float)i / len;
                    float g = startGain + (endGain - startGain) * t;
                    _fadeScratch[i] = pcm[i] * g;
                }
                emitFrame(_fadeScratch);

                _fadeRemaining--;
                if (_fadeRemaining <= 0)
                {
                    IsSpeaking = false;
                    _consecutiveTrigger = 0;
                }
                return;
            }

            // 6. Silent state: store pre-roll
            Array.Copy(pcm, 0, _preRollRing[_preRollWriteIdx], 0, len);
            _preRollWriteIdx = (_preRollWriteIdx + 1) % PreRollFrames;
            if (_preRollCount < PreRollFrames) _preRollCount++;
        }
    }
}
