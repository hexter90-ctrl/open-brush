// Copyright 2020 The Tilt Brush Authors
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//      http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

namespace TiltBrush
{
    public class AndroidMicAudioMonitor : MonoBehaviour
    {
        private const int kBufferSeconds = 1;
        private const int kPreferredSampleRate = 48000;

        private AudioClip m_MicClip;
        private float[] m_Samples;
        private string m_DeviceName = "";
        private int m_SampleRate = kPreferredSampleRate;
        private int m_ClipSampleCount;
        private bool m_CaptureRequested;
#if UNITY_ANDROID
        private bool m_WaitingForPermission;
#endif
        private float m_LastPeak;
        // Post-gain peak envelope (fast attack, ~150ms release) and the
        // smoothed noise-gate opening factor derived from it. See
        // AudioCaptureManager.RawLevel01 / CurrentLevel01 / MicNoiseGate01.
        private float m_LevelEnvelope;
        private float m_GateFactor;

        // AGC state (see AudioCaptureManager.MicAgcEnabled). The Quest
        // mic is tuned for the wearer's voice: distant venue sound can
        // arrive 30-40dB below speech, so at the old fixed manual gain
        // (max 24x) it stayed under the fixed 0.10 gate and the
        // visualizer received silence, while speech clipped. AGC tracks
        // a slow raw-level envelope and a minimum-statistics noise floor,
        // then adapts an extra gain so sustained external sound reaches
        // kAgcTargetLevel post-gain; loud close sound pulls the gain
        // below 1x instead. Unity's Microphone API exposes no Android
        // audio-source / noise-suppression / echo-cancellation control,
        // so platform voice processing cannot be switched off from here;
        // AGC + adaptive gate work on whatever the platform delivers.
        private const float kAgcTargetLevel = 0.35f;
        // Raw level below this is treated as no signal: AGC holds, then
        // relaxes toward 1x, instead of chasing the noise floor up.
        private const float kAgcSignalFloor = 0.0003f;
        private float m_AgcGain = 1.0f;
        private float m_AgcEnvelope;   // slow raw level estimate
        private float m_NoiseFloor;    // raw minimum-statistics floor
        private float m_SilenceSeconds;

        public int SampleRate { get { return m_SampleRate; } }
        public bool IsCapturing { get { return m_MicClip != null && Microphone.IsRecording(m_DeviceName); } }
        // True between Activate(true) and Activate(false), including while
        // waiting for mic permission. PromptSpeechRecognizer uses this to
        // suspend/restore capture around a recognition session.
        public bool CaptureRequested { get { return m_CaptureRequested; } }
        public float LastPeak { get { return m_LastPeak; } }

        public void Activate(bool active)
        {
            m_CaptureRequested = active;
            if (active)
            {
                StartCapture();
            }
            else
            {
                StopCapture();
            }
        }

        void Update()
        {
            if (!m_CaptureRequested)
            {
                return;
            }

#if UNITY_ANDROID
            if (m_WaitingForPermission)
            {
                if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
                {
                    return;
                }
                m_WaitingForPermission = false;
                StartCapture();
            }
#endif

            if (!IsCapturing)
            {
                return;
            }

            EnsureSampleBuffer();

            int micPosition = Microphone.GetPosition(m_DeviceName);
            if (micPosition < m_Samples.Length)
            {
                return;
            }

            int readPosition = micPosition - m_Samples.Length;
            if (readPosition < 0)
            {
                readPosition += m_ClipSampleCount;
            }

            if (!m_MicClip.GetData(m_Samples, readPosition))
            {
                return;
            }

            // Peak/RMS are measured on the raw (pre-gain) signal so
            // source detection thresholds keep their original meaning.
            ComputeRawPeakAndRms(out float rawPeak, out float rawRms);
            m_LastPeak = rawPeak;

            float manualGain = AudioCaptureManager.MicSensitivityGain;
            bool agcEnabled = AudioCaptureManager.MicAgcEnabled;
            float agcGain = agcEnabled
                ? UpdateAgc(rawPeak, rawRms, manualGain)
                : ResetAgc();
            float gain = manualGain * agcGain;
            float gateFactor = UpdateLevelAndGate(rawPeak, gain, agcEnabled);

            // Manual gain, AGC gain and noise gate are applied together:
            // while the gate is closed the visualizer receives silence,
            // so room noise does not move audio-reactive brushes. With
            // AGC on, a soft limiter replaces the hard clamp so loud
            // close speech saturates smoothly instead of clipping into
            // FFT harmonics; with AGC off the old clamp is kept exactly.
            float combinedGain = gain * gateFactor;
            if (combinedGain != 1.0f || agcEnabled)
            {
                for (int i = 0; i < m_Samples.Length; ++i)
                {
                    float sample = m_Samples[i] * combinedGain;
                    m_Samples[i] = agcEnabled
                        ? SoftLimit(sample)
                        : Mathf.Clamp(sample, -1.0f, 1.0f);
                }
            }
            AudioCaptureManager.CurrentAgcGain = agcGain;
            VisualizerManager.m_Instance.ProcessAudio(m_Samples, m_SampleRate);
        }

        private void StartCapture()
        {
            if (IsCapturing)
            {
                return;
            }

            ResetLevelAndGate();

            EnsureSampleBuffer();

#if UNITY_ANDROID
            if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
            {
                m_WaitingForPermission = true;
                Permission.RequestUserPermission(Permission.Microphone);
                return;
            }
#endif

            SelectDeviceAndSampleRate();
            m_MicClip = Microphone.Start(m_DeviceName, true, kBufferSeconds, m_SampleRate);
            m_ClipSampleCount = m_MicClip != null ? m_MicClip.samples : 0;
        }

        private void StopCapture()
        {
            if (Microphone.IsRecording(m_DeviceName))
            {
                Microphone.End(m_DeviceName);
            }
            m_MicClip = null;
#if UNITY_ANDROID
            m_WaitingForPermission = false;
#endif
            ResetLevelAndGate();
        }

        private void ResetLevelAndGate()
        {
            m_LevelEnvelope = 0.0f;
            m_GateFactor = 0.0f;
            ResetAgc();
            AudioCaptureManager.ResetMicLevels();
        }

        private float ResetAgc()
        {
            m_AgcGain = 1.0f;
            m_AgcEnvelope = 0.0f;
            m_NoiseFloor = 0.0f;
            m_SilenceSeconds = 0.0f;
            return 1.0f;
        }

        private void EnsureSampleBuffer()
        {
            if (m_Samples == null || m_Samples.Length != VisualizerManager.m_Instance.FFTSize)
            {
                m_Samples = new float[VisualizerManager.m_Instance.FFTSize];
            }
        }

        private void SelectDeviceAndSampleRate()
        {
            m_DeviceName = Microphone.devices.Length > 0 ? Microphone.devices[0] : "";
            Microphone.GetDeviceCaps(m_DeviceName, out int minFrequency, out int maxFrequency);

            if (maxFrequency <= 0)
            {
                m_SampleRate = kPreferredSampleRate;
            }
            else
            {
                int min = minFrequency > 0 ? minFrequency : 1;
                m_SampleRate = Mathf.Clamp(kPreferredSampleRate, min, maxFrequency);
            }
        }

        private void ComputeRawPeakAndRms(out float peak, out float rms)
        {
            peak = 0.0f;
            float sumSquares = 0.0f;
            for (int i = 0; i < m_Samples.Length; ++i)
            {
                float sample = m_Samples[i];
                peak = Mathf.Max(peak, Mathf.Abs(sample));
                sumSquares += sample * sample;
            }
            rms = m_Samples.Length > 0
                ? Mathf.Sqrt(sumSquares / m_Samples.Length)
                : 0.0f;
        }

        // Adapts and returns the AGC gain for this frame. Level estimate
        // blends RMS (stable for sustained music) with peak (transients),
        // smoothed with instant attack / ~400ms release so beats do not
        // pump the gain. Gain moves in the log domain: fast down
        // (~150ms) when the post-manual level exceeds the target, slower
        // up (~800ms) when quiet-but-present external sound sits below
        // it, and only while the signal stands clear of the tracked
        // noise floor. (Rise tau 1.2s: ~3s to reach working gain on
        // quiet external sound, per simulation.) In silence the gain
        // holds ~2s, then relaxes to
        // 1x so the next loud sound does not blast through at full AGC.
        private float UpdateAgc(float rawPeak, float rawRms, float manualGain)
        {
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);

            float level = Mathf.Max(rawRms * 2.5f, rawPeak * 0.9f);
            float decay = Mathf.Exp(-dt / 0.4f);
            m_AgcEnvelope = Mathf.Max(level, m_AgcEnvelope * decay);

            // Minimum-statistics noise floor: falls quickly toward quiet
            // moments, but only rises while the input is quiet in
            // absolute terms. Rising during continuous external sound
            // would reclassify that sound as noise and lift the adaptive
            // gate back over the signal AGC just raised (verified in
            // simulation: gate closed again within ~15s).
            if (m_NoiseFloor <= 0.0f)
            {
                // Seed low: seeding at the current envelope would make
                // already-playing external sound its own noise floor and
                // AGC would never engage.
                m_NoiseFloor = Mathf.Min(m_AgcEnvelope, kAgcSignalFloor);
            }
            else if (m_AgcEnvelope < m_NoiseFloor)
            {
                float rate = 1.0f - Mathf.Exp(-dt / 0.5f);
                m_NoiseFloor += (m_AgcEnvelope - m_NoiseFloor) * rate;
            }
            else if (m_AgcEnvelope < 0.001f)
            {
                float rate = 1.0f - Mathf.Exp(-dt / 30.0f);
                m_NoiseFloor += (m_AgcEnvelope - m_NoiseFloor) * rate;
            }

            bool signalPresent = m_AgcEnvelope > kAgcSignalFloor
                && (m_AgcEnvelope > m_NoiseFloor * 1.6f
                    || m_AgcEnvelope > 0.01f);
            float maxAgc = Mathf.Min(
                AudioCaptureManager.kMicAgcGainMax,
                AudioCaptureManager.kMicTotalGainMax / Mathf.Max(manualGain, 0.01f));
            float desired;
            float tau;
            if (signalPresent)
            {
                m_SilenceSeconds = 0.0f;
                desired = Mathf.Clamp(
                    kAgcTargetLevel / Mathf.Max(m_AgcEnvelope * manualGain, 1e-6f),
                    AudioCaptureManager.kMicAgcGainMin, maxAgc);
                tau = desired < m_AgcGain ? 0.15f : 1.2f;
            }
            else
            {
                m_SilenceSeconds += dt;
                if (m_SilenceSeconds < 2.0f)
                {
                    return m_AgcGain;
                }
                desired = 1.0f;
                tau = 2.0f;
            }

            float step = 1.0f - Mathf.Exp(-dt / tau);
            float logGain = Mathf.Lerp(
                Mathf.Log(m_AgcGain), Mathf.Log(desired), step);
            m_AgcGain = Mathf.Clamp(
                Mathf.Exp(logGain),
                AudioCaptureManager.kMicAgcGainMin, maxAgc);
            return m_AgcGain;
        }

        // Soft saturation above 0.8, asymptoting to 1.0.
        private static float SoftLimit(float sample)
        {
            float magnitude = Mathf.Abs(sample);
            if (magnitude <= 0.8f)
            {
                return sample;
            }
            float excess = (magnitude - 0.8f) / 0.2f;
            float limited = 0.8f + 0.2f * (excess / (1.0f + excess));
            return sample < 0.0f ? -limited : limited;
        }

        // Updates the published mic levels and returns the noise-gate
        // opening factor (0 = closed, 1 = fully open) to apply to this
        // frame's samples.
        private float UpdateLevelAndGate(float rawPeak, float gain, bool agcEnabled)
        {
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);

            // Peak envelope in the post-gain domain: instant attack so
            // transients register, ~150ms release so the gauge and beat
            // reaction do not jitter between frames.
            float boostedPeak = Mathf.Clamp01(rawPeak * gain);
            float decay = Mathf.Exp(-dt / 0.15f);
            m_LevelEnvelope = Mathf.Max(boostedPeak, m_LevelEnvelope * decay);

            // Soft knee: closed at/below the gate, fully open once the
            // envelope reaches 1.5x the gate. The factor itself is smoothed
            // (fast open, slower close) so the gate does not chatter or
            // click when the signal hovers around the threshold.
            // Gate operates on the post-AGC signal. With AGC on, the
            // threshold adapts to the tracked noise floor amplified by
            // the total gain (capped), so raising quiet external sound
            // above the old fixed gate does not also hold the gate open
            // on room noise between sounds. AGC off: fixed gate, as
            // before.
            float gate = AudioCaptureManager.MicNoiseGate01;
            if (agcEnabled)
            {
                gate = Mathf.Clamp(
                    Mathf.Max(gate, m_NoiseFloor * gain * 1.6f),
                    gate, 0.25f);
            }
            AudioCaptureManager.EffectiveGate01 = gate;
            float target = Mathf.Clamp01((m_LevelEnvelope - gate) / (gate * 0.5f));
            float rate = 1.0f - Mathf.Exp(-dt / (target > m_GateFactor ? 0.03f : 0.15f));
            m_GateFactor += (target - m_GateFactor) * rate;
            if (target <= 0.0f && m_GateFactor < 0.001f)
            {
                m_GateFactor = 0.0f;
            }

            AudioCaptureManager.RawLevel01 = Mathf.Clamp01(m_LevelEnvelope);
            AudioCaptureManager.CurrentLevel01 =
                Mathf.Clamp01(m_LevelEnvelope * m_GateFactor);
            return m_GateFactor;
        }
    }
}
