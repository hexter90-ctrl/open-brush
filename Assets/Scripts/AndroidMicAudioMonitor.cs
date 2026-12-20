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

            // Peak is measured on the raw (pre-gain) signal so source
            // detection thresholds keep their original meaning.
            float rawPeak = ComputeRawPeak();
            m_LastPeak = rawPeak;

            float gain = AudioCaptureManager.MicSensitivityGain;
            float gateFactor = UpdateLevelAndGate(rawPeak, gain);

            // Sensitivity gain and noise gate are applied together: while
            // the gate is closed the visualizer receives silence, so room
            // noise does not move audio-reactive brushes.
            float combinedGain = gain * gateFactor;
            if (combinedGain != 1.0f)
            {
                for (int i = 0; i < m_Samples.Length; ++i)
                {
                    m_Samples[i] = Mathf.Clamp(m_Samples[i] * combinedGain, -1.0f, 1.0f);
                }
            }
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
            AudioCaptureManager.ResetMicLevels();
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

        private float ComputeRawPeak()
        {
            float peak = 0.0f;
            for (int i = 0; i < m_Samples.Length; ++i)
            {
                float sample = m_Samples[i];
                peak = Mathf.Max(peak, Mathf.Abs(sample));
            }

            return peak;
        }

        // Updates the published mic levels and returns the noise-gate
        // opening factor (0 = closed, 1 = fully open) to apply to this
        // frame's samples.
        private float UpdateLevelAndGate(float rawPeak, float gain)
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
            float gate = AudioCaptureManager.MicNoiseGate01;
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
