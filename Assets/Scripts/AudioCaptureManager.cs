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

using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

namespace TiltBrush
{

    // This is the stack of audio objects that we create, and notes on how to clean them up.
    //
    // Class                Interface       Notes                                   Needs disposal?
    // --------------------------------------------------------------------------------------------
    // MMDevice                             Needs dispose                           MUST DISPOSE
    //
    // WasapiCapture        ISoundIn        Does _not_ dispose this.Device          MUST DISPOSE
    //  m_AudioCapture                      this.Device (sometimes a default device)
    //                                      Provides DataAvailable
    //
    // SoundInSource        IWaveSource     Removes self from base.DataAvailable    MUST DISPOSE
    //                                      Does _not_ dispose this.SoundIn
    //                                      this.SoundIn (cannot get at if disposed)
    //                                      Consumes base.DataAvailable, provides DataAvailable
    //
    // WaveToSampleBase     ISampleSource   Just disposes wrapped
    //                                      Cannot get at wrapped
    //
    // SingleBlockNotify    ISampleSource   Disposes wrapped if DisposeBaseSource=true
    //  m_FinalSouce                        this.BaseSource
    //

    public class AudioCaptureManager : MonoBehaviour
    {
#if UNITY_ANDROID
        private const float kAndroidSourceProbeSeconds = 6.0f;
        private const float kAndroidSignalThreshold = 0.0001f;
#endif

        // Number of seconds to delay before searching for active audio device.
        // From experimentation this seems to be the minimum to ensure we don't pick up
        // any residual audio.
        const float DEVICE_SEARCH_DELAY = 1.0f;

        private enum AudioCaptureType
        {
            File,
            System,
            App,
            Mic,
            Script
        }

        static public AudioCaptureManager m_Instance;

        // Microphone sensitivity boost. The Android mic path has no gain or
        // normalization (unlike desktop system audio), so quiet mics barely
        // move the visualizer. Samples are multiplied by this gain (and
        // clamped) in AndroidMicAudioMonitor before ProcessAudio. The UI
        // slider maps this range logarithmically (see AudioVizPopUpWindow),
        // so each step is a constant ratio rather than a constant amount.
        private const string kMicSensitivityGainKey = "Audio_MicSensitivityGain";
        public const float kMicSensitivityGainMin = 0.5f;
        public const float kMicSensitivityGainMax = 24.0f;
        public const float kMicSensitivityGainDefault = 8.0f;

        private static float s_MicSensitivityGain;
        private static bool s_MicSensitivityGainLoaded;

        public static float MicSensitivityGain
        {
            get
            {
                if (!s_MicSensitivityGainLoaded)
                {
                    s_MicSensitivityGain = Mathf.Clamp(
                        PlayerPrefs.GetFloat(kMicSensitivityGainKey, kMicSensitivityGainDefault),
                        kMicSensitivityGainMin, kMicSensitivityGainMax);
                    s_MicSensitivityGainLoaded = true;
                }
                return s_MicSensitivityGain;
            }
            set
            {
                s_MicSensitivityGain = Mathf.Clamp(value, kMicSensitivityGainMin, kMicSensitivityGainMax);
                s_MicSensitivityGainLoaded = true;
                // Persisted on slider interaction end (PlayerPrefs.Save there),
                // not on every change while dragging.
                PlayerPrefs.SetFloat(kMicSensitivityGainKey, s_MicSensitivityGain);
            }
        }

        // Noise gate threshold, in the same 0..1 domain as RawLevel01 /
        // CurrentLevel01 (post-gain peak envelope). Mic signal whose
        // envelope stays below this is not passed to the visualizer, so
        // room noise does not keep audio-reactive brushes moving even at
        // high sensitivity. There is no UI slider for it yet (the AudioViz
        // popup has no room for a second slider); it is shown as the Gate
        // line on the popup's level gauge and can be tuned here / via
        // PlayerPrefs.
        private const string kMicNoiseGateKey = "Audio_MicNoiseGate01";
        public const float kMicNoiseGateMin = 0.01f;
        public const float kMicNoiseGateMax = 0.5f;
        public const float kMicNoiseGateDefault = 0.10f;

        private static float s_MicNoiseGate;
        private static bool s_MicNoiseGateLoaded;

        public static float MicNoiseGate01
        {
            get
            {
                if (!s_MicNoiseGateLoaded)
                {
                    s_MicNoiseGate = Mathf.Clamp(
                        PlayerPrefs.GetFloat(kMicNoiseGateKey, kMicNoiseGateDefault),
                        kMicNoiseGateMin, kMicNoiseGateMax);
                    s_MicNoiseGateLoaded = true;
                }
                return s_MicNoiseGate;
            }
            set
            {
                s_MicNoiseGate = Mathf.Clamp(value, kMicNoiseGateMin, kMicNoiseGateMax);
                s_MicNoiseGateLoaded = true;
                PlayerPrefs.SetFloat(kMicNoiseGateKey, s_MicNoiseGate);
            }
        }

        // Live microphone level for other systems (level gauge, animation
        // beat reaction, ...). Both are 0..1 peak-envelope values in the
        // post-gain domain, i.e. what the visualizer sees after
        // MicSensitivityGain is applied, updated every frame by
        // AndroidMicAudioMonitor while the mic is capturing and reset to 0
        // when capture stops. They are not fed by the app/system/file
        // audio sources.
        //
        // RawLevel01 is the level before the noise gate; CurrentLevel01 is
        // after the gate (0 while the envelope is below MicNoiseGate01,
        // ramping to the raw level as the envelope rises above it).
        public static float RawLevel01 { get; internal set; }
        public static float CurrentLevel01 { get; internal set; }

        // Automatic gain control for the mic path (performance use: the
        // Quest mic is voice-focused, so distant venue sound arrives far
        // quieter than the wearer's own voice and a fixed manual gain
        // either misses the room or clips on speech). When enabled,
        // AndroidMicAudioMonitor tracks the raw input level and adapts an
        // extra gain on top of MicSensitivityGain: up (to
        // kMicAgcGainMax, with the manual*AGC total capped) while quiet
        // external sound is present, down below 1x for loud close sound.
        // The noise gate then operates on the post-AGC signal with an
        // adaptive threshold derived from the tracked noise floor (see
        // EffectiveGate01). Default OFF so the out-of-box path is exactly
        // the stage3 manual-gain/fixed-gate path that was verified on
        // the headset (key bumped to V2); toggled from the AudioViz popup.
        private const string kMicAgcEnabledKey = "Audio_MicAgcEnabledV2";
        public const float kMicAgcGainMin = 0.25f;
        public const float kMicAgcGainMax = 48.0f;
        // Cap on MicSensitivityGain * AGC gain, so max manual + max AGC
        // cannot amplify the noise floor without bound.
        public const float kMicTotalGainMax = 256.0f;

        private static bool s_MicAgcEnabled;
        private static bool s_MicAgcEnabledLoaded;

        public static bool MicAgcEnabled
        {
            get
            {
                if (!s_MicAgcEnabledLoaded)
                {
                    s_MicAgcEnabled = PlayerPrefs.GetInt(kMicAgcEnabledKey, 0) != 0;
                    s_MicAgcEnabledLoaded = true;
                }
                return s_MicAgcEnabled;
            }
            set
            {
                s_MicAgcEnabled = value;
                s_MicAgcEnabledLoaded = true;
                PlayerPrefs.SetInt(kMicAgcEnabledKey, value ? 1 : 0);
                PlayerPrefs.Save();
            }
        }

        // Live AGC state for the popup gauge: current automatic gain
        // (1 while AGC is off or capture is stopped) and the gate
        // threshold actually in use, in the post-gain 0..1 domain. With
        // AGC on the effective gate rises above MicNoiseGate01 when the
        // tracked noise floor, amplified by the total gain, would
        // otherwise hold the gate open on room noise alone.
        public static float CurrentAgcGain { get; internal set; } = 1.0f;

        // Venue (performance) mic input mode. Off: Unity Microphone API
        // (platform voice processing, no source/effect control). On:
        // native Android AudioRecord, preferring UNPROCESSED when the
        // device reports support, else VOICE_RECOGNITION, with
        // NoiseSuppressor / AcousticEchoCanceler / AutomaticGainControl
        // effects explicitly disabled where present -- external venue
        // sound is far less aggressively filtered than on the voice
        // path. Falls back to the Unity mic if AudioRecord cannot
        // start, delivers no samples, or delivers exact silence.
        // Default OFF (stage3 behaviour; key bumped to V2 so devices
        // that saved the stage4 default-on start from the known-good
        // Unity path); toggled from the AudioViz popup so the two
        // paths can be compared on the headset.
        private const string kMicVenueModeKey = "Audio_MicVenueModeV2";
        private static bool s_MicVenueMode;
        private static bool s_MicVenueModeLoaded;

        public static bool MicVenueModeEnabled
        {
            get
            {
                if (!s_MicVenueModeLoaded)
                {
                    s_MicVenueMode = PlayerPrefs.GetInt(kMicVenueModeKey, 0) != 0;
                    s_MicVenueModeLoaded = true;
                }
                return s_MicVenueMode;
            }
            set
            {
                s_MicVenueMode = value;
                s_MicVenueModeLoaded = true;
                PlayerPrefs.SetInt(kMicVenueModeKey, value ? 1 : 0);
                PlayerPrefs.Save();
            }
        }

        // Short label of the input path actually in use, for the popup
        // venue toggle: "UNPROC", "VOICE-REC", "MIC", "UNITY" (fallback
        // or venue mode off), "" while capture is stopped.
        public static string MicInputSourceLabel { get; internal set; } = "";
        public static float EffectiveGate01 { get; internal set; } = kMicNoiseGateDefault;

        // Live diagnostics for the AudioViz popup, so a dead input path
        // is visible on the headset instead of a silent zero gauge:
        // raw (pre-gain) peak of the latest frame and a short capture
        // state ("PERM WAIT", "PERM DENIED", "MIC UNITY", "VENUE
        // UNPROC", "SILENT-RESTART", "STOPPED", ...).
        public static float MicRawPeak { get; internal set; }
        public static string MicDiagState { get; internal set; } = "STOPPED";
        public static bool MicPermissionDenied { get; internal set; }

        public static bool HasMicPermission
        {
            get
            {
#if UNITY_ANDROID && !UNITY_EDITOR
                return Permission.HasUserAuthorizedPermission(Permission.Microphone);
#else
                return true;
#endif
            }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private static bool s_MicPermissionRequestInFlight;
#endif

        // Explicit RECORD_AUDIO request. The manifest declares the
        // permission (verified in both stage3/stage4 APKs), but the
        // request used to happen only deep inside mic capture start,
        // which the app-audio probe could postpone indefinitely -- so
        // no permission popup ever appeared and the gauge stayed at
        // zero. Called when audio-reactive mode is requested and when
        // the AudioViz popup opens. If the user has permanently
        // denied it, Android shows nothing; MicPermissionDenied then
        // drives the popup's settings guidance text.
        public static void EnsureMicPermission()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (HasMicPermission)
            {
                MicPermissionDenied = false;
                return;
            }
            if (s_MicPermissionRequestInFlight)
            {
                return;
            }
            s_MicPermissionRequestInFlight = true;
            MicDiagState = "PERM WAIT";
            var callbacks = new PermissionCallbacks();
            callbacks.PermissionGranted += _ =>
            {
                s_MicPermissionRequestInFlight = false;
                MicPermissionDenied = false;
            };
            callbacks.PermissionDenied += _ =>
            {
                s_MicPermissionRequestInFlight = false;
                MicPermissionDenied = true;
                MicDiagState = "PERM DENIED";
            };
            callbacks.PermissionRequestDismissed += _ =>
            {
                s_MicPermissionRequestInFlight = false;
                if (!HasMicPermission)
                {
                    MicPermissionDenied = true;
                    MicDiagState = "PERM DENIED";
                }
            };
            Permission.RequestUserPermission(Permission.Microphone, callbacks);
#endif
        }

        internal static void ResetMicLevels()
        {
            RawLevel01 = 0.0f;
            CurrentLevel01 = 0.0f;
            CurrentAgcGain = 1.0f;
            EffectiveGate01 = MicNoiseGate01;
            MicRawPeak = 0.0f;
        }

        [SerializeField] private SystemAudioMonitor m_SystemAudio;
        [SerializeField] private GameObject m_FileAudio;
        [SerializeField] private GameObject m_AppAudio;

        private AudioCaptureType m_Type;
        private AndroidMicAudioMonitor m_MicAudio;
        private int m_CaptureRequestedCount;
#if UNITY_ANDROID
        private float m_AndroidSourceProbeStartTime;
#endif

        void Awake()
        {
            m_Instance = this;
            EnsureMicAudioMonitor();
            ResetAudioCaptureType();
        }

        private void ResetAudioCaptureType()
        {
            m_Instance = this;
            if (LuaManager.Instance != null) LuaManager.Instance.VisualizerScriptingEnabled = false;
#if UNITY_ANDROID
            StopAndroidCaptureSources();
#endif
#if UNITY_ANDROID
            // Go straight to the microphone. The old app-audio-first
            // probe only switched to Mic after 6s with no app-audio
            // peak, and every UI/brush sound reset that timer -- so
            // mic capture (and the RECORD_AUDIO permission request
            // inside it) could be postponed indefinitely while the
            // popup reported audio found and the gauge stayed at
            // zero. XR Brush audio-reactive use is mic/venue-first.
            m_Type = AudioCaptureType.Mic;
#elif UNITY_IOS
            m_Type = AudioCaptureType.App;
#else
            m_Type = AudioCaptureType.System;
#endif
            m_CaptureRequestedCount = 0;

        }

        private void EnsureMicAudioMonitor()
        {
            if (m_MicAudio != null)
            {
                return;
            }

            var micAudio = new GameObject("AndroidMicAudio");
            micAudio.transform.SetParent(transform, false);
            micAudio.SetActive(true);
            m_MicAudio = micAudio.AddComponent<AndroidMicAudioMonitor>();
        }

        public bool CaptureRequested
        {
            get { return m_CaptureRequestedCount > 0; }
        }

        public void EnableScripting()
        {
            m_FileAudio.SetActive(false);
            m_AppAudio.SetActive(false);
            m_MicAudio.Activate(false);
            m_SystemAudio.gameObject.SetActive(false);
            m_Type = AudioCaptureType.Script;
            LuaManager.Instance.VisualizerScriptingEnabled = true;
            App.Instance.AudioReactiveBrushesActive(true);
        }

        public void DisableScripting()
        {
            App.Instance.AudioReactiveBrushesActive(false);
            ResetAudioCaptureType();
        }

        public void EnableAudioFileSource(bool enable, string path)
        {
            if (enable)
            {
                LuaManager.Instance.VisualizerScriptingEnabled = false;
                m_AppAudio.SetActive(false);
                m_MicAudio.Activate(false);
                m_SystemAudio.Deactivate();
                m_SystemAudio.gameObject.SetActive(false);
                m_Type = AudioCaptureType.File;
                StartCoroutine(LoadAudio(path));
            }
            else
            {
                ResetAudioCaptureType();
            }
        }

        IEnumerator LoadAudio(string path)
        {
            using (UnityWebRequest www = UnityWebRequestMultimedia.GetAudioClip("file://" + path, AudioType.UNKNOWN))
            {
                yield return www.SendWebRequest();

                if (www.result == UnityWebRequest.Result.Success)
                {
                    var audioSource = m_FileAudio.GetComponent<AudioSource>();
                    AudioClip audioClip = DownloadHandlerAudioClip.GetContent(www);
                    audioSource.clip = audioClip;
                    audioSource.Play();
                }
                else
                {
                    Debug.LogError("Failed to load audio: " + www.error);
                }
            }
        }

        public int SampleRate
        {
            get
            {
                switch (m_Type)
                {
                    case AudioCaptureType.File:
                        // TODO: Define this.
                        return 0;
                    case AudioCaptureType.System:
                        return m_SystemAudio.GetAudioDeviceSampleRate();
                    case AudioCaptureType.App:
                        return AudioSettings.outputSampleRate;
                    case AudioCaptureType.Mic:
                        return m_MicAudio.SampleRate;
                    case AudioCaptureType.Script:
                        return LuaManager.Instance.ScriptedWaveformSampleRate;
                }
                return 0;
            }
        }

        public bool IsCapturingAudio
        {
            get
            {
                switch (m_Type)
                {
                    case AudioCaptureType.File:
                        return m_FileAudio.activeSelf;
                    case AudioCaptureType.System:
                        return m_SystemAudio.gameObject.activeSelf && m_SystemAudio.AudioDeviceSelected();
                    case AudioCaptureType.App:
                        return m_AppAudio.activeSelf;
                    case AudioCaptureType.Mic:
                        return m_MicAudio.IsCapturing;
                    case AudioCaptureType.Script:
                        return LuaManager.Instance.VisualizerScriptingEnabled;
                }
                return false;
            }
        }

        public string GetCaptureStatusMessage()
        {
            switch (m_Type)
            {
                case AudioCaptureType.File: return "Listening to audio file";
                case AudioCaptureType.System: return m_SystemAudio.GetCaptureStatusMessage();
                case AudioCaptureType.App: return "Listening to app audio";
                case AudioCaptureType.Mic:
                    if (!HasMicPermission)
                    {
                        return MicPermissionDenied
                            ? "Mic permission needed: Settings > Apps > XR Brush > Permissions > Microphone"
                            : "Waiting for mic permission";
                    }
                    return "Listening to microphone";
                case AudioCaptureType.Script: return "Scripted Waveform";
            }
            return "";
        }

        public void CaptureAudio(bool bCapture)
        {
            if (bCapture)
            {
                EnsureMicPermission();
            }
            bool bWasRequested = CaptureRequested;
            m_CaptureRequestedCount += bCapture ? 1 : -1;
            Debug.Assert(m_CaptureRequestedCount >= 0);

            switch (m_Type)
            {
                case AudioCaptureType.File:
                    // TODO: Handle case where bCapture=true is called while capture is active.
                    m_FileAudio.SetActive(bCapture);
                    m_FileAudio.GetComponent<VisualizerScript>().Activate(bCapture);
                    break;
                case AudioCaptureType.System:
                    // Protect against spamming requests.
                    if (!bWasRequested && CaptureRequested)
                    {
                        AudioManager.m_Instance.StopAudio();
                        AudioManager.Enabled = false;
                        PointerManager.m_Instance.ResetPointerAudio();
                        m_SystemAudio.gameObject.SetActive(true);
                        m_SystemAudio.Activate(DEVICE_SEARCH_DELAY);
                    }
                    else if (bWasRequested && !CaptureRequested)
                    {
                        AudioManager.Enabled = true;
                        PointerManager.m_Instance.ResetPointerAudio();
                        m_SystemAudio.Deactivate();
                        m_SystemAudio.gameObject.SetActive(false);
                    }
                    break;
                case AudioCaptureType.App:
                    bool appAudioWasActive = m_AppAudio.activeSelf;
                    if (!bWasRequested && CaptureRequested)
                    {
                        ResetAndroidSourceProbeTimer();
                    }
                    m_AppAudio.SetActive(CaptureRequested);
                    if (appAudioWasActive != m_AppAudio.activeSelf)
                    {
                        VisualizerManager.m_Instance.AudioCaptureStatusChange(m_AppAudio.activeSelf);
                    }
                    break;
                case AudioCaptureType.Mic:
                    m_MicAudio.Activate(CaptureRequested);
                    VisualizerManager.m_Instance.AudioCaptureStatusChange(CaptureRequested);
                    break;
                case AudioCaptureType.Script:
                    break;
            }
        }

#if UNITY_ANDROID
        void Update()
        {
            if (!CaptureRequested)
            {
                return;
            }

            if (m_Type == AudioCaptureType.App)
            {
                var appMonitor = m_AppAudio.GetComponent<AppAudioMonitor>();
                if (appMonitor != null && appMonitor.LastPeak > kAndroidSignalThreshold)
                {
                    ResetAndroidSourceProbeTimer();
                    return;
                }
                if (Time.unscaledTime - m_AndroidSourceProbeStartTime > kAndroidSourceProbeSeconds)
                {
                    SwitchAndroidCaptureSource(AudioCaptureType.Mic);
                }
            }
        }

        private void SwitchAndroidCaptureSource(AudioCaptureType nextType)
        {
            StopAndroidCaptureSources();

            m_Type = nextType;
            ResetAndroidSourceProbeTimer();

            if (m_Type == AudioCaptureType.App)
            {
                m_AppAudio.SetActive(true);
                VisualizerManager.m_Instance.AudioCaptureStatusChange(true);
            }
            else if (m_Type == AudioCaptureType.Mic)
            {
                m_MicAudio.Activate(true);
                VisualizerManager.m_Instance.AudioCaptureStatusChange(true);
            }
        }

        private void StopAndroidCaptureSources()
        {
            m_AppAudio.SetActive(false);
            m_MicAudio.Activate(false);
        }

        private void ResetAndroidSourceProbeTimer()
        {
            m_AndroidSourceProbeStartTime = Time.unscaledTime;
        }

#else
        private void ResetAndroidSourceProbeTimer() { }
#endif
    }
}
