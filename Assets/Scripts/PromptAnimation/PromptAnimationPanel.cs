// Prompt Animation panel (v3 UI).
//
// A dedicated core panel (PanelType.PromptAnimation), cloned from the
// Layers panel prefab with its layer widgets stripped; every control here
// is assembled in code from widget prefabs, following the
// ScriptParametersPopUpWindow / AudioVizPopUpWindow pattern. Buttons are
// TextOptionButtons dispatched through SketchControlsScript.GlobalCommands
// (PromptAnim* commands); the speed control is an AdvancedSlider.
//
// Two instances exist (basic + advanced mode, like the Keijiro panel), so
// status text and speech-result handling are static/shared: only the
// shared handler applies a recognized prompt, and both instances show the
// same status. Preset/play highlights refresh on
// PromptAnimationManager.StateChanged plus a slow poll, because the active
// preset depends on the current selection, which changes without firing
// StateChanged.

using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace TiltBrush
{
    public class PromptAnimationPanel : BasePanel
    {
        [SerializeField] private GameObject m_TextButtonPrefab;
        [SerializeField] private GameObject m_SliderPrefab;
        [SerializeField] private GameObject m_KeyboardPopupPrefab;

        private static readonly PromptAnimPreset[] kPresets =
        {
            PromptAnimPreset.Sway,
            PromptAnimPreset.Float,
            PromptAnimPreset.Spin,
            PromptAnimPreset.Pulse,
            PromptAnimPreset.Orbit,
            PromptAnimPreset.Reveal,
        };

        private static readonly Dictionary<PromptAnimPreset, string> kPresetLabels =
            new Dictionary<PromptAnimPreset, string>
            {
                { PromptAnimPreset.Sway, "Sway 흔들" },
                { PromptAnimPreset.Float, "Float 둥실" },
                { PromptAnimPreset.Spin, "Spin 회전" },
                { PromptAnimPreset.Pulse, "Pulse 맥동" },
                { PromptAnimPreset.Orbit, "Orbit 궤도" },
                { PromptAnimPreset.Reveal, "Reveal 등장" },
            };

        private static readonly List<PromptAnimationPanel> s_Instances =
            new List<PromptAnimationPanel>();
        private static bool s_SpeechSubscribed;
        private static string s_Status =
            "획을 선택하거나 활성 레이어에 프리셋을 적용하세요. 음성으로도 말할 수 있어요.";
        private static bool s_SuggestKeyboard;

        private readonly Dictionary<PromptAnimPreset, TextOptionButton> m_PresetButtons =
            new Dictionary<PromptAnimPreset, TextOptionButton>();
        private TextOptionButton m_PlayButton;
        private TextOptionButton m_VoiceButton;
        private TextOptionButton m_KeyboardButton;
        private TextOptionButton m_StatusButton;
        private AdvancedSlider m_SpeedSlider;
        private bool m_Built;

        protected override void Awake()
        {
            base.Awake();
            s_Instances.Add(this);
            EnsureSpeechSubscription();
            BuildWidgets();
            PromptAnimationManager.Instance.StateChanged += RefreshState;
            RefreshState();
            // Selection changes do not fire StateChanged; poll slowly so
            // preset highlights follow the selection / active layer.
            InvokeRepeating(nameof(RefreshState), 0.5f, 0.5f);
        }

        private void OnDestroy()
        {
            s_Instances.Remove(this);
            if (PromptAnimationManager.Instance != null)
            {
                PromptAnimationManager.Instance.StateChanged -= RefreshState;
            }
        }

        // ---- Widget assembly ----

        private void BuildWidgets()
        {
            if (m_TextButtonPrefab == null || m_SliderPrefab == null || m_Mesh == null)
            {
                Debug.LogError("PromptAnimationPanel: widget prefabs not assigned.");
                return;
            }
            Transform parent = m_Mesh.transform;
            const float kFrontZ = -0.05f;
            var buttonScale = new Vector3(0.85f, 0.9f, 1f);

            CreateButton(parent, "Prompt Animation", "Prompt Animation",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, 0.79f, kFrontZ), new Vector3(1.85f, 0.75f, 1f));

            for (int i = 0; i < kPresets.Length; i++)
            {
                PromptAnimPreset preset = kPresets[i];
                float x = (i % 2 == 0) ? -0.43f : 0.43f;
                float y = 0.60f - (i / 2) * 0.19f;
                m_PresetButtons[preset] = CreateButton(parent,
                    kPresetLabels[preset],
                    $"{preset} - 선택한 획 또는 활성 레이어에 적용/해제",
                    SketchControlsScript.GlobalCommands.PromptAnimTogglePreset,
                    (int)preset, new Vector3(x, y, kFrontZ), buttonScale);
            }

            m_PlayButton = CreateButton(parent, "Play 재생", "Play / Pause",
                SketchControlsScript.GlobalCommands.PromptAnimTogglePlay, -1,
                new Vector3(-0.43f, 0.05f, kFrontZ), buttonScale);
            CreateButton(parent, "Clear All", "모든 애니메이션 지우기",
                SketchControlsScript.GlobalCommands.PromptAnimClear, -1,
                new Vector3(0.43f, 0.05f, kFrontZ), buttonScale);

            BuildSpeedSlider(parent, new Vector3(0f, -0.15f, -0.04f));

            m_VoiceButton = CreateButton(parent, "Voice 음성", "음성으로 애니메이션 말하기",
                SketchControlsScript.GlobalCommands.PromptAnimVoice, -1,
                new Vector3(-0.43f, -0.38f, kFrontZ), buttonScale);
            m_KeyboardButton = CreateButton(parent, "Keyboard 키보드", "키보드로 프롬프트 입력",
                SketchControlsScript.GlobalCommands.PromptAnimKeyboard, -1,
                new Vector3(0.43f, -0.38f, kFrontZ), buttonScale);

            m_StatusButton = CreateButton(parent, s_Status, "Prompt Animation status",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, -0.64f, kFrontZ), new Vector3(1.85f, 1.3f, 1f));
            var statusText = m_StatusButton.GetComponentInChildren<TextMeshPro>();
            if (statusText != null)
            {
                statusText.fontSize = 5.5f;
                statusText.textWrappingMode = TextWrappingModes.Normal;
            }

            m_Built = true;
        }

        private TextOptionButton CreateButton(Transform parent, string label,
            string description, SketchControlsScript.GlobalCommands command,
            int commandParam, Vector3 localPosition, Vector3 localScale)
        {
            GameObject instance = Instantiate(m_TextButtonPrefab, parent);
            instance.name = $"PromptAnim_{label}";
            instance.transform.localPosition = localPosition;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = localScale;
            instance.SetActive(true);

            var button = instance.GetComponent<TextOptionButton>();
            button.m_Command = command;
            button.SetCommandParameters(commandParam);
            // The widget prefab ships with transparent highlight colors.
            button.m_ColorSelected = new Color(0.25f, 0.8f, 0.4f, 0.9f);
            button.m_ColorDeselected = new Color(0f, 0f, 0f, 0f);
            button.ButtonLabel = label;
            button.SetDescriptionText(description);
            button.SetButtonSelected(false);
            // BaseButton captured its base scale / z during Awake, before we
            // positioned it; re-register so hover scaling uses our transform.
            button.RegisterComponent();
            return button;
        }

        private void BuildSpeedSlider(Transform parent, Vector3 localPosition)
        {
            GameObject instance = Instantiate(m_SliderPrefab, parent);
            instance.name = "PromptAnim_SpeedSlider";
            instance.transform.localPosition = localPosition;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = new Vector3(0.9f, 0.9f, 0.9f);
            instance.SetActive(true);

            m_SpeedSlider = instance.GetComponent<AdvancedSlider>();
            m_SpeedSlider.SliderType = SliderTypes.Float;
            m_SpeedSlider.SetMin(0.1f);
            m_SpeedSlider.SetMax(3f);
            m_SpeedSlider.SetDescriptionText("Speed 속도");
            m_SpeedSlider.SetInitialValueAndUpdate(
                Mathf.Clamp(PromptAnimationManager.Instance.GlobalSpeed, 0.1f, 3f));
            m_SpeedSlider.onUpdateValue.AddListener(
                value => PromptAnimationManager.Instance.SetGlobalSpeed(value.z));
            m_SpeedSlider.RegisterComponent();
        }

        // ---- State refresh ----

        private void RefreshState()
        {
            if (!m_Built)
            {
                return;
            }
            var manager = PromptAnimationManager.Instance;
            foreach (var pair in m_PresetButtons)
            {
                pair.Value.SetButtonSelected(
                    manager.IsPresetActiveOnSelectionOrActiveLayer(pair.Key));
            }
            if (m_PlayButton != null)
            {
                m_PlayButton.ButtonLabel = manager.IsPlaying ? "Pause 일시정지" : "Play 재생";
                m_PlayButton.SetButtonSelected(manager.IsPlaying);
            }
            if (m_VoiceButton != null)
            {
                m_VoiceButton.SetButtonSelected(PromptSpeechRecognizer.IsListening);
            }
            if (m_KeyboardButton != null)
            {
                m_KeyboardButton.SetButtonSelected(s_SuggestKeyboard);
            }
            if (m_StatusButton != null && m_StatusButton.ButtonLabel != s_Status)
            {
                m_StatusButton.ButtonLabel = s_Status;
            }
            if (m_SpeedSlider != null)
            {
                float speed = Mathf.Clamp(manager.GlobalSpeed, 0.1f, 3f);
                if (Mathf.Abs(m_SpeedSlider.CurrentValueAbsolute - speed) > 0.01f)
                {
                    // Does not fire onUpdateValue, so no feedback loop.
                    m_SpeedSlider.SetInitialValueAndUpdate(speed);
                }
            }
        }

        private static void RefreshAll()
        {
            foreach (var panel in s_Instances)
            {
                panel.RefreshState();
            }
        }

        public static void SetSharedStatus(string status)
        {
            s_Status = status;
            RefreshAll();
        }

        // ---- Voice / keyboard entry points (GlobalCommands dispatch) ----

        public static void HandleVoiceCommand()
        {
            s_SuggestKeyboard = false;
            if (PromptSpeechRecognizer.IsListening)
            {
                PromptSpeechRecognizer.Cancel();
                RefreshAll();
                return;
            }
            PromptSpeechRecognizer.StartListening();
            RefreshAll();
        }

        public static void HandleKeyboardCommand()
        {
            s_SuggestKeyboard = false;
            var panel = ActivePanel();
            if (panel == null)
            {
                SetSharedStatus("키보드를 열 패널을 찾을 수 없어요.");
                return;
            }
            panel.OpenKeyboard();
        }

        private static PromptAnimationPanel ActivePanel()
        {
            if (PanelManager.m_Instance != null)
            {
                var active = PanelManager.m_Instance.GetActivePanelByType(
                    PanelType.PromptAnimation) as PromptAnimationPanel;
                if (active != null)
                {
                    return active;
                }
            }
            return s_Instances.Count > 0 ? s_Instances[0] : null;
        }

        private void OpenKeyboard()
        {
            if (m_KeyboardPopupPrefab == null)
            {
                SetSharedStatus("키보드 팝업이 연결되어 있지 않아요.");
                return;
            }
            // Set before CreatePopUp: KeyboardPopUpWindow.Init reads
            // m_InitialText and copies it to m_LastInput.
            KeyboardPopUpWindow.m_InitialText = "";
            KeyboardPopUpWindow.m_LastInput = "";
            CreatePopUp(m_KeyboardPopupPrefab, Vector3.zero, false, true);
            if (PanelPopUp != null)
            {
                PanelPopUp.m_OnClose += OnKeyboardClosed;
            }
        }

        private void OnKeyboardClosed()
        {
            string text = KeyboardPopUpWindow.m_LastInput;
            if (string.IsNullOrWhiteSpace(text))
            {
                SetSharedStatus("키보드 입력을 취소했어요.");
                return;
            }
            ApplyPromptAndReport(text.Trim());
        }

        // ---- Speech results (shared, subscribed once) ----

        private static void EnsureSpeechSubscription()
        {
            if (s_SpeechSubscribed)
            {
                return;
            }
            s_SpeechSubscribed = true;
            PromptSpeechRecognizer.PartialResult += text =>
                SetSharedStatus($"듣는 중: {text}");
            PromptSpeechRecognizer.FinalResult += ApplyPromptAndReport;
            PromptSpeechRecognizer.Error += message =>
            {
                // Point at the keyboard fallback when voice fails.
                s_SuggestKeyboard = true;
                SetSharedStatus($"{message} 키보드 버튼으로 입력할 수도 있어요.");
            };
            PromptSpeechRecognizer.StatusChanged += SetSharedStatus;
        }

        private static void ApplyPromptAndReport(string text)
        {
            s_SuggestKeyboard = false;
            List<string> applied = PromptAnimationManager.Instance.ApplyPromptText(text);
            if (applied.Count > 0)
            {
                SetSharedStatus($"\"{text}\" → {string.Join(", ", applied)}");
            }
            else
            {
                SetSharedStatus(
                    $"\"{text}\" → 적용할 애니메이션을 찾지 못했어요. " +
                    "예: 흔들리게, 빙글빙글 돌아, 둥실 떠다녀, 빠르게");
            }
            RefreshAll();
        }
    }
}
