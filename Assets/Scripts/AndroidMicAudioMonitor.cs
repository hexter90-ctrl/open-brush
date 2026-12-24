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

using System;
using System.Runtime.InteropServices;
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
        // so venue mode (below) bypasses it with a native AudioRecord;
        // AGC + adaptive gate then work on the less-filtered signal.
        private const float kAgcTargetLevel = 0.35f;
        // Raw level below this is treated as no signal: AGC holds, then
        // relaxes toward 1x, instead of chasing the noise floor up.
        private const float kAgcSignalFloor = 0.0003f;
        private float m_AgcGain = 1.0f;
        private float m_AgcEnvelope;   // slow raw level estimate
        private float m_NoiseFloor;    // raw minimum-statistics floor
        private float m_SilenceSeconds;

        // Venue-mode native input (see AudioCaptureManager.
        // MicVenueModeEnabled). AndroidJavaObject AudioRecord reading
        // PCM16 mono at 48kHz, non-blocking, into a ring buffer; the
        // latest FFTSize samples feed the same gain/gate/AGC path as
        // the Unity mic clip. Source preference: UNPROCESSED (only when
        // AudioManager reports support -- otherwise Android silently
        // treats it as DEFAULT with voice processing still on), then
        // VOICE_RECOGNITION (no AGC/NS by spec), then MIC. Platform
        // NoiseSuppressor / AcousticEchoCanceler / AutomaticGainControl
        // effects are disabled on the session where present. Any
        // failure, or 3s without samples, falls back to Unity
        // Microphone for the rest of the capture session.
        private const int kAudioSourceMic = 1;
        private const int kAudioSourceVoiceRecognition = 6;
        private const int kAudioSourceUnprocessed = 9;
        private const int kChannelInMono = 16;
        private const int kEncodingPcm16 = 2;
        private const int kReadNonBlocking = 1;
#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject m_AudioRecord;
        private AndroidJavaObject[] m_DisabledEffects;
#endif
        // Direct ByteBuffer for AudioRecord.read(ByteBuffer, ...).
        // The short[] overload cannot be used through
        // AndroidJavaObject: Unity marshals primitive arrays by copy,
        // so Java fills its own copy and the C# array stays all-zero
        // forever while read() happily returns a sample count. That
        // was the stage4 regression: Venue mode delivered exact
        // silence, the no-sample watchdog never fired (samples were
        // "arriving"), and toggling Venue off could leave capture in
        // a dead state with no retry. A direct buffer's memory is
        // shared, so Marshal.Copy sees the real PCM16 data.
        private const int kNativeBufferBytes = 8192;
#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject m_NativeBuffer;
        private IntPtr m_NativeBufferAddress;
#endif
        private byte[] m_NativeBytes;
        private float[] m_NativeRing;
        private int m_NativeRingWrite;
        private int m_NativeSamplesReceived;
        private float m_NativeNoSampleSeconds;
        private bool m_NativeActive;
        private bool m_NativeFailed;
        private bool m_ActiveVenueMode;
        // Exact-zero (digital silence) watchdogs. A live mic always
        // has a noise floor, so seconds of bit-exact zeros mean the
        // input path is broken (silent AudioRecord source, mic held
        // by another recorder, marshaling failure), not a quiet room.
        private float m_NativeZeroSeconds;
        private float m_UnityZeroSeconds;
        private int m_UnityRestartAttempts;
        private float m_RestartRetrySeconds;
        private int m_LastMicPosition = -1;
        private float m_MicPositionStuckSeconds;

        public int SampleRate { get { return m_SampleRate; } }
        public bool IsCapturing
        {
            get
            {
                return m_NativeActive
                    || (m_MicClip != null && Microphone.IsRecording(m_DeviceName));
            }
        }
        // True between Activate(true) and Activate(false), including while
        // waiting for mic permission. PromptSpeechRecognizer uses this to
        // suspend/restore capture around a recognition session.
        public bool CaptureRequested { get { return m_CaptureRequested; } }
        public float LastPeak { get { return m_LastPeak; } }

        public void Activate(bool active)
        {
            if (active && !m_CaptureRequested)
            {
                m_UnityRestartAttempts = 0;
                m_RestartRetrySeconds = 0.0f;
            }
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
                    AudioCaptureManager.MicDiagState =
                        AudioCaptureManager.MicPermissionDenied
                            ? "PERM DENIED" : "PERM WAIT";
                    return;
                }
                m_WaitingForPermission = false;
                StartCapture();
            }
#endif

            // Venue-mode toggle takes effect immediately: restart the
            // capture on the other input path. This must also run
            // when capture is currently dead (a failed start used to
            // leave IsCapturing false forever, so toggling Venue off
            // never restarted the Unity mic -- stage4 regression).
            if (AudioCaptureManager.MicVenueModeEnabled != m_ActiveVenueMode)
            {
                m_NativeFailed = false;
                m_UnityRestartAttempts = 0;
                if (IsCapturing)
                {
                    StopCapture();
                }
                StartCapture();
                if (!IsCapturing)
                {
                    return;
                }
            }

            if (!IsCapturing)
            {
                // Never sit in a dead state while capture is requested:
                // a start can fail transiently (mic still held by the
                // previous AudioRecord session, permission race), so
                // retry once a second until capture is live. This is
                // what guarantees at least stage3 behaviour.
                m_RestartRetrySeconds += Time.unscaledDeltaTime;
                if (m_RestartRetrySeconds >= 1.0f)
                {
                    m_RestartRetrySeconds = 0.0f;
                    StartCapture();
                }
                return;
            }
            m_RestartRetrySeconds = 0.0f;

            EnsureSampleBuffer();

            if (m_NativeActive)
            {
                if (!ReadNativeSamples())
                {
                    return;
                }
            }
            else
            {
            int micPosition = Microphone.GetPosition(m_DeviceName);
            if (micPosition == m_LastMicPosition)
            {
                // Clip position not advancing: recording is wedged
                // (mic held elsewhere / route change). Restart instead
                // of reading the same stale window forever.
                m_MicPositionStuckSeconds += Time.unscaledDeltaTime;
                if (m_MicPositionStuckSeconds > 2.0f)
                {
                    m_MicPositionStuckSeconds = 0.0f;
                    m_LastMicPosition = -1;
                    m_UnityRestartAttempts++;
                    AudioCaptureManager.MicDiagState = "STUCK-RESTART";
                    Debug.LogWarning(
                        "Unity mic: position stuck for 2s, restarting capture");
                    StopCapture();
                    StartCapture();
                }
                return;
            }
            m_LastMicPosition = micPosition;
            m_MicPositionStuckSeconds = 0.0f;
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
            }

            // Peak/RMS are measured on the raw (pre-gain) signal so
            // source detection thresholds keep their original meaning.
            ComputeRawPeakAndRms(out float rawPeak, out float rawRms);
            m_LastPeak = rawPeak;
            AudioCaptureManager.MicRawPeak = rawPeak;
            AudioCaptureManager.MicDiagState = m_NativeActive
                ? "VENUE " + AudioCaptureManager.MicInputSourceLabel
                : "MIC UNITY";

            if (!m_NativeActive)
            {
                // Unity-path silence watchdog: exact zeros for 4s mean
                // the clip is not really recording (e.g. mic still held
                // by a just-released AudioRecord). Restart a few times
                // per activation instead of staying silent forever.
                if (rawPeak <= 0.0f)
                {
                    // No restart cap: capping at 3 left a permanently
                    // silent capture if the mic stayed contended
                    // longer than ~12s. A live mic always has a noise
                    // floor, so exact zeros are never a quiet room.
                    m_UnityZeroSeconds += Time.unscaledDeltaTime;
                    if (m_UnityZeroSeconds > 4.0f)
                    {
                        m_UnityRestartAttempts++;
                        m_UnityZeroSeconds = 0.0f;
                        AudioCaptureManager.MicDiagState = "SILENT-RESTART";
                        Debug.LogWarning(
                            "Unity mic: exact silence for 4s, restarting "
                            + $"capture (attempt {m_UnityRestartAttempts})");
                        StopCapture();
                        StartCapture();
                        return;
                    }
                }
                else
                {
                    m_UnityZeroSeconds = 0.0f;
                    m_UnityRestartAttempts = 0;
                }
            }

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
                // No capture without permission; Update() starts it
                // automatically once granted.
                m_WaitingForPermission = true;
                AudioCaptureManager.EnsureMicPermission();
                return;
            }
#endif

            m_ActiveVenueMode = AudioCaptureManager.MicVenueModeEnabled;
            if (m_ActiveVenueMode && !m_NativeFailed && StartNativeCapture())
            {
                return;
            }

            SelectDeviceAndSampleRate();
            m_MicClip = Microphone.Start(m_DeviceName, true, kBufferSeconds, m_SampleRate);
            m_ClipSampleCount = m_MicClip != null ? m_MicClip.samples : 0;
            AudioCaptureManager.MicInputSourceLabel =
                m_MicClip != null ? "UNITY" : "";
        }

        private bool StartNativeCapture()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                bool unprocessedSupported = false;
                using (var unityPlayer = new AndroidJavaClass(
                    "com.unity3d.player.UnityPlayer"))
                using (var activity = unityPlayer.GetStatic<AndroidJavaObject>(
                    "currentActivity"))
                using (var audioManager = activity.Call<AndroidJavaObject>(
                    "getSystemService", "audio"))
                {
                    string property = audioManager.Call<string>(
                        "getProperty",
                        "android.media.property.SUPPORT_AUDIO_SOURCE_UNPROCESSED");
                    unprocessedSupported = property == "true";
                }

                int[] sources = unprocessedSupported
                    ? new[]
                    {
                        kAudioSourceUnprocessed,
                        kAudioSourceVoiceRecognition,
                        kAudioSourceMic,
                    }
                    : new[]
                    {
                        kAudioSourceVoiceRecognition,
                        kAudioSourceMic,
                    };
                string[] labels = unprocessedSupported
                    ? new[] { "UNPROC", "VOICE-REC", "MIC" }
                    : new[] { "VOICE-REC", "MIC" };

                using (var audioRecordClass = new AndroidJavaClass(
                    "android.media.AudioRecord"))
                {
                    int minBuffer = audioRecordClass.CallStatic<int>(
                        "getMinBufferSize", kPreferredSampleRate,
                        kChannelInMono, kEncodingPcm16);
                    if (minBuffer <= 0)
                    {
                        return false;
                    }
                    int bufferSize = Mathf.Max(minBuffer, kPreferredSampleRate);
                    for (int i = 0; i < sources.Length; ++i)
                    {
                        var record = new AndroidJavaObject(
                            "android.media.AudioRecord", sources[i],
                            kPreferredSampleRate, kChannelInMono,
                            kEncodingPcm16, bufferSize);
                        if (record.Call<int>("getState") != 1)
                        {
                            record.Call("release");
                            record.Dispose();
                            continue;
                        }
                        m_AudioRecord = record;
                        m_SampleRate = kPreferredSampleRate;
                        DisablePlatformEffects(
                            record.Call<int>("getAudioSessionId"));
                        record.Call("startRecording");
                        if (record.Call<int>("getRecordingState") != 3)
                        {
                            StopNativeCapture();
                            continue;
                        }
                        if (!AllocateNativeBuffer())
                        {
                            StopNativeCapture();
                            continue;
                        }
                        m_NativeBytes = new byte[kNativeBufferBytes];
                        m_NativeRing = new float[16384];
                        m_NativeRingWrite = 0;
                        m_NativeSamplesReceived = 0;
                        m_NativeNoSampleSeconds = 0.0f;
                        m_NativeZeroSeconds = 0.0f;
                        m_NativeActive = true;
                        AudioCaptureManager.MicInputSourceLabel = labels[i];
                        Debug.Log(
                            $"Venue mic: AudioRecord source {labels[i]} "
                            + $"(unprocessedSupported={unprocessedSupported})");
                        return true;
                    }
                }
            }
            catch (System.Exception ex)
            {
                Debug.LogWarning($"Venue mic start failed: {ex.Message}");
                StopNativeCapture();
            }
#endif
            return false;
        }

        private bool AllocateNativeBuffer()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var byteBufferClass = new AndroidJavaClass(
                    "java.nio.ByteBuffer"))
                {
                    m_NativeBuffer = byteBufferClass.CallStatic<AndroidJavaObject>(
                        "allocateDirect", kNativeBufferBytes);
                }
                using (var byteOrderClass = new AndroidJavaClass(
                    "java.nio.ByteOrder"))
                using (var nativeOrder = byteOrderClass.CallStatic<AndroidJavaObject>(
                    "nativeOrder"))
                {
                    m_NativeBuffer.Call<AndroidJavaObject>(
                        "order", nativeOrder);
                }
                unsafe
                {
                    m_NativeBufferAddress = (IntPtr)
                        AndroidJNI.GetDirectBufferAddress(
                            m_NativeBuffer.GetRawObject());
                }
                return m_NativeBufferAddress != IntPtr.Zero;
            }
            catch (Exception ex)
            {
                Debug.LogWarning(
                    $"Venue mic: direct buffer failed: {ex.Message}");
                return false;
            }
#else
            return false;
#endif
        }

        private void DisablePlatformEffects(int sessionId)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            string[] effectClasses =
            {
                "android.media.audiofx.NoiseSuppressor",
                "android.media.audiofx.AcousticEchoCanceler",
                "android.media.audiofx.AutomaticGainControl",
            };
            var effects = new System.Collections.Generic.List<AndroidJavaObject>();
            foreach (string effectClass in effectClasses)
            {
                try
                {
                    using (var cls = new AndroidJavaClass(effectClass))
                    {
                        if (!cls.CallStatic<bool>("isAvailable"))
                        {
                            continue;
                        }
                        var effect = cls.CallStatic<AndroidJavaObject>(
                            "create", sessionId);
                        if (effect != null)
                        {
                            effect.Call<int>("setEnabled", false);
                            effects.Add(effect);
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    Debug.LogWarning(
                        $"Venue mic: disabling {effectClass} failed: {ex.Message}");
                }
            }
            m_DisabledEffects = effects.ToArray();
#endif
        }

        private void StopNativeCapture()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (m_DisabledEffects != null)
            {
                foreach (var effect in m_DisabledEffects)
                {
                    try
                    {
                        effect.Call("release");
                        effect.Dispose();
                    }
                    catch (System.Exception)
                    {
                    }
                }
                m_DisabledEffects = null;
            }
            if (m_AudioRecord != null)
            {
                try
                {
                    m_AudioRecord.Call("stop");
                    m_AudioRecord.Call("release");
                    m_AudioRecord.Dispose();
                }
                catch (System.Exception)
                {
                }
                m_AudioRecord = null;
            }
#endif
#if UNITY_ANDROID && !UNITY_EDITOR
            if (m_NativeBuffer != null)
            {
                try
                {
                    m_NativeBuffer.Dispose();
                }
                catch (Exception)
                {
                }
                m_NativeBuffer = null;
            }
            m_NativeBufferAddress = IntPtr.Zero;
#endif
            m_NativeActive = false;
            m_NativeZeroSeconds = 0.0f;
        }

        // Reads available PCM16 into the ring and copies the latest
        // FFTSize samples into m_Samples. Returns false until enough
        // samples have arrived; falls back to the Unity mic if the
        // native path delivers nothing for 3 seconds.
        private bool ReadNativeSamples()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                m_NativeBuffer.Call<AndroidJavaObject>("clear");
                int readBytes = m_AudioRecord.Call<int>(
                    "read", m_NativeBuffer, kNativeBufferBytes,
                    kReadNonBlocking);
                if (readBytes > 0)
                {
                    m_NativeNoSampleSeconds = 0.0f;
                    Marshal.Copy(
                        m_NativeBufferAddress, m_NativeBytes, 0,
                        readBytes);
                    int read = readBytes / 2;
                    float peak = 0.0f;
                    for (int i = 0; i < read; ++i)
                    {
                        float sample =
                            BitConverter.ToInt16(m_NativeBytes, i * 2)
                            / 32768.0f;
                        peak = Mathf.Max(peak, Mathf.Abs(sample));
                        m_NativeRing[m_NativeRingWrite] = sample;
                        m_NativeRingWrite =
                            (m_NativeRingWrite + 1) % m_NativeRing.Length;
                    }
                    m_NativeSamplesReceived += read;
                    // Silence watchdog: samples arriving but bit-exact
                    // zero for 2.5s means this source is delivering
                    // digital silence (unsupported UNPROCESSED, mic
                    // contention, ...). Fall back to the Unity mic for
                    // the rest of the session instead of staying mute.
                    if (peak <= 0.0f)
                    {
                        m_NativeZeroSeconds += Time.unscaledDeltaTime;
                        if (m_NativeZeroSeconds > 2.5f)
                        {
                            Debug.LogWarning(
                                "Venue mic: exact silence for 2.5s, "
                                + "falling back to Unity microphone");
                            m_NativeFailed = true;
                            StopNativeCapture();
                            StartCapture();
                            return false;
                        }
                    }
                    else
                    {
                        m_NativeZeroSeconds = 0.0f;
                    }
                }
                else
                {
                    // 0 = nothing ready yet; negative = AudioRecord
                    // error code. Either way, 3s without samples
                    // falls back to the Unity mic.
                    m_NativeNoSampleSeconds += Time.unscaledDeltaTime;
                    if (m_NativeNoSampleSeconds > 3.0f)
                    {
                        Debug.LogWarning(
                            $"Venue mic: no samples for 3s (read={readBytes}), "
                            + "falling back to Unity microphone");
                        m_NativeFailed = true;
                        StopNativeCapture();
                        StartCapture();
                    }
                    return false;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"Venue mic read failed: {ex.Message}");
                m_NativeFailed = true;
                StopNativeCapture();
                StartCapture();
                return false;
            }
#endif
            if (m_NativeSamplesReceived < m_Samples.Length)
            {
                return false;
            }
            int start = m_NativeRingWrite - m_Samples.Length;
            for (int i = 0; i < m_Samples.Length; ++i)
            {
                int index = (start + i) % m_NativeRing.Length;
                if (index < 0)
                {
                    index += m_NativeRing.Length;
                }
                m_Samples[i] = m_NativeRing[index];
            }
            return true;
        }

        private void StopCapture()
        {
            StopNativeCapture();
            if (Microphone.IsRecording(m_DeviceName))
            {
                Microphone.End(m_DeviceName);
            }
            m_MicClip = null;
            m_LastMicPosition = -1;
            m_MicPositionStuckSeconds = 0.0f;
            AudioCaptureManager.MicInputSourceLabel = "";
            if (!m_CaptureRequested)
            {
                AudioCaptureManager.MicDiagState = "STOPPED";
            }
            if (!m_CaptureRequested)
            {
                // Next explicit activation retries the native path.
                m_NativeFailed = false;
            }
#if UNITY_ANDROID
            m_WaitingForPermission = false;
#endif
            ResetLevelAndGate();
        }

        private void ResetLevelAndGate()
        {
            m_LevelEnvelope = 0.0f;
            m_GateFactor = 0.0f;
            m_UnityZeroSeconds = 0.0f;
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
                    gate, 0.20f);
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
