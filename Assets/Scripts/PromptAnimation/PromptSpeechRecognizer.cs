// Speech input for prompt animation (v3), via Android SpeechRecognizer.
//
// Static facade: StartListening() begins one recognition session (ko-KR
// first, retrying once with the device default locale if Korean is
// unsupported), Cancel() aborts it. All events are raised on the Unity main
// thread: Android callbacks arrive on the Android UI thread, extract their
// strings there, and enqueue the event for a hidden runner MonoBehaviour to
// dispatch from Update(). The runner also enforces a session timeout so a
// recognizer that never calls back cannot wedge the UI or hold the mic.
//
// While listening, the audio-reactive mic monitor (AndroidMicAudioMonitor)
// is suspended if it was capturing, because two mic consumers at once make
// recognition fail with ERROR_AUDIO / ERROR_RECOGNIZER_BUSY on Quest. It is
// restored when the session ends, however it ends.
//
// Requires RECORD_AUDIO (already in the manifest) and the
// <queries> RecognitionService declaration so the recognition service is
// visible under Android 11+ package-visibility rules.

using System;
using System.Collections.Generic;
using UnityEngine;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

namespace TiltBrush
{
    public static class PromptSpeechRecognizer
    {
        /// Partial transcript while the user is still speaking.
        public static event Action<string> PartialResult;
        /// Final transcript. Fired once per successful session.
        public static event Action<string> FinalResult;
        /// User-facing failure message (Korean), including the error code.
        public static event Action<string> Error;
        /// User-facing progress message (listening / processing / cancelled).
        public static event Action<string> StatusChanged;

        public static bool IsListening { get; private set; }

        private const string kPreferredLanguage = "ko-KR";
        private const float kSessionTimeoutSeconds = 20f;

        // Android SpeechRecognizer error codes.
        private const int kErrorNetworkTimeout = 1;
        private const int kErrorNetwork = 2;
        private const int kErrorAudio = 3;
        private const int kErrorServer = 4;
        private const int kErrorClient = 5;
        private const int kErrorSpeechTimeout = 6;
        private const int kErrorNoMatch = 7;
        private const int kErrorRecognizerBusy = 8;
        private const int kErrorInsufficientPermissions = 9;
        private const int kErrorTooManyRequests = 10;
        private const int kErrorServerDisconnected = 11;
        private const int kErrorLanguageNotSupported = 12;
        private const int kErrorLanguageUnavailable = 13;

        private static readonly Queue<Action> s_MainThreadQueue = new Queue<Action>();
        private static readonly object s_QueueLock = new object();

        private static Runner s_Runner;
        private static int s_Generation;
        private static float s_SessionDeadline;
        private static bool s_RetriedWithDefaultLocale;

        // Mic monitor suspended for the current session, if any.
        private static AndroidMicAudioMonitor s_SuspendedMicMonitor;

#if UNITY_ANDROID && !UNITY_EDITOR
        // Held for the whole session so the JNI objects / proxy are not
        // collected while Android still holds references to them.
        private static AndroidJavaObject s_Recognizer;
        private static AndroidJavaObject s_Intent;
        private static RecognitionListenerProxy s_Listener;
#endif

        /// Starts a recognition session. Returns false (and fires Error)
        /// when recognition cannot start at all: unsupported platform, no
        /// recognition service, or missing mic permission. A session that
        /// starts reports its outcome through FinalResult / Error.
        public static bool StartListening()
        {
            if (IsListening)
            {
                return true;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            if (Application.platform != RuntimePlatform.Android)
            {
                FireError("음성 인식은 Quest에서만 사용할 수 있어요.");
                return false;
            }
            if (!Permission.HasUserAuthorizedPermission(Permission.Microphone))
            {
                Permission.RequestUserPermission(Permission.Microphone);
                FireError("마이크 권한이 필요해요. 권한을 허용한 뒤 음성 버튼을 다시 눌러 주세요.");
                return false;
            }

            AndroidJavaObject context = AndroidUtils.GetContext();
            if (context == null)
            {
                FireError("음성 인식을 시작할 수 없어요 (Android 컨텍스트 없음).");
                return false;
            }
            try
            {
                using (var recognizerClass =
                       new AndroidJavaClass("android.speech.SpeechRecognizer"))
                {
                    bool available = recognizerClass.CallStatic<bool>(
                        "isRecognitionAvailable", context);
                    if (!available)
                    {
                        FireError("이 기기에서 음성 인식 서비스를 찾을 수 없어요.");
                        return false;
                    }
                }
            }
            catch (AndroidJavaException e)
            {
                Debug.LogWarning($"PromptSpeechRecognizer: availability check failed: {e.Message}");
                FireError("음성 인식 서비스를 확인할 수 없어요.");
                return false;
            }

            EnsureRunner();
            SuspendMicMonitor();
            IsListening = true;
            s_RetriedWithDefaultLocale = false;
            s_SessionDeadline = Time.unscaledTime + kSessionTimeoutSeconds;
            StartInternal(context, kPreferredLanguage);
            StatusChanged?.Invoke("듣고 있어요... 말씀하세요. (예: 흔들리게 해줘)");
            return true;
#else
            FireError("음성 인식은 Quest에서만 사용할 수 있어요.");
            return false;
#endif
        }

        public static void Cancel()
        {
            if (!IsListening)
            {
                return;
            }
            EndSession();
            StatusChanged?.Invoke("음성 입력을 취소했어요.");
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private static void StartInternal(AndroidJavaObject context, string language)
        {
            int generation = ++s_Generation;
            // SpeechRecognizer must be created and driven from the Android
            // main (UI) thread.
            context.Call("runOnUiThread", new AndroidJavaRunnable(() =>
            {
                try
                {
                    using (var recognizerClass =
                           new AndroidJavaClass("android.speech.SpeechRecognizer"))
                    {
                        s_Recognizer = recognizerClass.CallStatic<AndroidJavaObject>(
                            "createSpeechRecognizer", context);
                    }
                    if (s_Recognizer == null)
                    {
                        Enqueue(() => HandleError(generation, kErrorClient));
                        return;
                    }

                    s_Listener = new RecognitionListenerProxy(generation);
                    s_Recognizer.Call("setRecognitionListener", s_Listener);

                    s_Intent = new AndroidJavaObject(
                        "android.content.Intent",
                        "android.speech.action.RECOGNIZE_SPEECH");
                    s_Intent.Call<AndroidJavaObject>(
                        "putExtra", "android.speech.extra.LANGUAGE_MODEL", "free_form");
                    if (!string.IsNullOrEmpty(language))
                    {
                        s_Intent.Call<AndroidJavaObject>(
                            "putExtra", "android.speech.extra.LANGUAGE", language);
                    }
                    s_Intent.Call<AndroidJavaObject>(
                        "putExtra", "android.speech.extra.PARTIAL_RESULTS", true);
                    s_Intent.Call<AndroidJavaObject>(
                        "putExtra", "android.speech.extra.MAX_RESULTS", 3);
                    // Give the speaker a little more trailing silence before
                    // the recognizer decides the phrase is over.
                    s_Intent.Call<AndroidJavaObject>(
                        "putExtra",
                        "android.speech.extra.SPEECH_INPUT_COMPLETE_SILENCE_LENGTH_MILLIS",
                        2000L);
                    string packageName = context.Call<string>("getPackageName");
                    if (!string.IsNullOrEmpty(packageName))
                    {
                        s_Intent.Call<AndroidJavaObject>(
                            "putExtra", "android.speech.extra.CALLING_PACKAGE", packageName);
                    }

                    s_Recognizer.Call("startListening", s_Intent);
                }
                catch (AndroidJavaException e)
                {
                    Debug.LogWarning($"PromptSpeechRecognizer: start failed: {e.Message}");
                    Enqueue(() => HandleError(generation, kErrorClient));
                }
            }));
        }

        private static void DestroyRecognizerOnUiThread()
        {
            AndroidJavaObject recognizer = s_Recognizer;
            AndroidJavaObject intent = s_Intent;
            s_Recognizer = null;
            s_Intent = null;
            s_Listener = null;
            if (recognizer == null && intent == null)
            {
                return;
            }
            AndroidJavaObject context = AndroidUtils.GetContext();
            if (context == null)
            {
                recognizer?.Dispose();
                intent?.Dispose();
                return;
            }
            context.Call("runOnUiThread", new AndroidJavaRunnable(() =>
            {
                try
                {
                    recognizer?.Call("destroy");
                }
                catch (AndroidJavaException)
                {
                    // Already gone; nothing to clean up.
                }
                recognizer?.Dispose();
                intent?.Dispose();
            }));
        }
#endif

        // ---- Session lifecycle (main thread) ----

        private static void HandleFinalResult(int generation, string text)
        {
            if (generation != s_Generation || !IsListening)
            {
                return;
            }
            EndSession();
            if (string.IsNullOrWhiteSpace(text))
            {
                FireError("말씀하신 내용을 알아듣지 못했어요. 다시 시도해 주세요.");
                return;
            }
            FinalResult?.Invoke(text.Trim());
        }

        private static void HandlePartialResult(int generation, string text)
        {
            if (generation != s_Generation || !IsListening ||
                string.IsNullOrWhiteSpace(text))
            {
                return;
            }
            PartialResult?.Invoke(text.Trim());
        }

        private static void HandleError(int generation, int errorCode)
        {
            if (generation != s_Generation || !IsListening)
            {
                return;
            }
            // Korean unsupported/unavailable on this device: retry once
            // with the device default locale before giving up. The mic
            // stays suspended and the session stays "listening".
            if ((errorCode == kErrorLanguageNotSupported ||
                 errorCode == kErrorLanguageUnavailable) &&
                !s_RetriedWithDefaultLocale)
            {
                s_RetriedWithDefaultLocale = true;
                s_SessionDeadline = Time.unscaledTime + kSessionTimeoutSeconds;
                StatusChanged?.Invoke("한국어 인식을 쓸 수 없어 기본 언어로 다시 시도해요...");
#if UNITY_ANDROID && !UNITY_EDITOR
                DestroyRecognizerOnUiThread();
                AndroidJavaObject context = AndroidUtils.GetContext();
                if (context != null)
                {
                    StartInternal(context, null);
                    return;
                }
#endif
            }
            EndSession();
            FireError(ErrorMessage(errorCode));
        }

        private static void HandleStatus(int generation, string message)
        {
            if (generation != s_Generation || !IsListening)
            {
                return;
            }
            StatusChanged?.Invoke(message);
        }

        /// Ends the session without firing FinalResult/Error: invalidates
        /// pending callbacks, destroys the recognizer, restores the mic.
        private static void EndSession()
        {
            IsListening = false;
            s_Generation++;
#if UNITY_ANDROID && !UNITY_EDITOR
            DestroyRecognizerOnUiThread();
#endif
            RestoreMicMonitor();
        }

        private static void CheckTimeout()
        {
            if (IsListening && Time.unscaledTime > s_SessionDeadline)
            {
                EndSession();
                FireError("음성 인식이 응답하지 않아 중단했어요. 다시 시도해 주세요.");
            }
        }

        private static string ErrorMessage(int errorCode)
        {
            string detail;
            switch (errorCode)
            {
                case kErrorSpeechTimeout:
                case kErrorNoMatch:
                    detail = "말씀하신 내용을 알아듣지 못했어요. 마이크에 가까이서 다시 말씀해 주세요.";
                    break;
                case kErrorInsufficientPermissions:
                    detail = "마이크 권한이 없어 음성 인식을 쓸 수 없어요. 설정에서 권한을 허용해 주세요.";
                    break;
                case kErrorLanguageNotSupported:
                case kErrorLanguageUnavailable:
                    detail = "이 기기에서 한국어 음성 인식을 쓸 수 없어요.";
                    break;
                case kErrorRecognizerBusy:
                case kErrorTooManyRequests:
                    detail = "음성 인식이 사용 중이에요. 잠시 뒤 다시 시도해 주세요.";
                    break;
                case kErrorAudio:
                    detail = "마이크 오디오를 가져오지 못했어요. 오디오 반응 브러쉬를 끄고 다시 시도해 주세요.";
                    break;
                case kErrorNetwork:
                case kErrorNetworkTimeout:
                case kErrorServer:
                case kErrorServerDisconnected:
                    detail = "음성 인식 서버에 연결하지 못했어요. 네트워크를 확인해 주세요.";
                    break;
                default:
                    detail = "음성 인식에 실패했어요.";
                    break;
            }
            return $"{detail} (오류 {errorCode})";
        }

        private static void FireError(string message)
        {
            Error?.Invoke(message);
        }

        // ---- Mic contention ----

        private static void SuspendMicMonitor()
        {
            s_SuspendedMicMonitor = null;
            var monitor = UnityEngine.Object.FindObjectOfType<AndroidMicAudioMonitor>();
            if (monitor != null && monitor.CaptureRequested)
            {
                monitor.Activate(false);
                s_SuspendedMicMonitor = monitor;
            }
        }

        private static void RestoreMicMonitor()
        {
            if (s_SuspendedMicMonitor != null)
            {
                s_SuspendedMicMonitor.Activate(true);
                s_SuspendedMicMonitor = null;
            }
        }

        // ---- Main-thread marshalling ----

        private static void Enqueue(Action action)
        {
            lock (s_QueueLock)
            {
                s_MainThreadQueue.Enqueue(action);
            }
        }

        private static void EnsureRunner()
        {
            if (s_Runner != null)
            {
                return;
            }
            var gameObject = new GameObject("PromptSpeechRecognizer");
            UnityEngine.Object.DontDestroyOnLoad(gameObject);
            s_Runner = gameObject.AddComponent<Runner>();
        }

        private class Runner : MonoBehaviour
        {
            private void Update()
            {
                while (true)
                {
                    Action action;
                    lock (s_QueueLock)
                    {
                        if (s_MainThreadQueue.Count == 0)
                        {
                            break;
                        }
                        action = s_MainThreadQueue.Dequeue();
                    }
                    action?.Invoke();
                }
                CheckTimeout();
            }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        /// android.speech.RecognitionListener. Callbacks run on the Android
        /// UI thread; strings are extracted there and only plain data is
        /// queued for the main thread.
        private class RecognitionListenerProxy : AndroidJavaProxy
        {
            private readonly int m_Generation;

            public RecognitionListenerProxy(int generation)
                : base("android.speech.RecognitionListener")
            {
                m_Generation = generation;
            }

            public void onReadyForSpeech(AndroidJavaObject bundle)
            {
                Enqueue(() => HandleStatus(m_Generation,
                    "듣고 있어요... 말씀하세요. (예: 흔들리게 해줘)"));
            }

            public void onBeginningOfSpeech()
            {
                Enqueue(() => HandleStatus(m_Generation, "인식 중..."));
            }

            public void onRmsChanged(float rmsdB)
            {
            }

            public void onBufferReceived(byte[] buffer)
            {
            }

            public void onEndOfSpeech()
            {
                Enqueue(() => HandleStatus(m_Generation, "처리 중..."));
            }

            public void onError(int error)
            {
                Enqueue(() => HandleError(m_Generation, error));
            }

            public void onResults(AndroidJavaObject bundle)
            {
                string text = FirstResult(bundle);
                Enqueue(() => HandleFinalResult(m_Generation, text));
            }

            public void onPartialResults(AndroidJavaObject bundle)
            {
                string text = FirstResult(bundle);
                Enqueue(() => HandlePartialResult(m_Generation, text));
            }

            public void onEvent(int eventType, AndroidJavaObject bundle)
            {
            }

            private static string FirstResult(AndroidJavaObject bundle)
            {
                if (bundle == null)
                {
                    return null;
                }
                try
                {
                    using (AndroidJavaObject results = bundle.Call<AndroidJavaObject>(
                               "getStringArrayList", "results_recognition"))
                    {
                        if (results == null || results.Call<int>("size") == 0)
                        {
                            return null;
                        }
                        return results.Call<string>("get", 0);
                    }
                }
                catch (AndroidJavaException e)
                {
                    Debug.LogWarning(
                        $"PromptSpeechRecognizer: reading results failed: {e.Message}");
                    return null;
                }
            }
        }
#endif
    }
}
