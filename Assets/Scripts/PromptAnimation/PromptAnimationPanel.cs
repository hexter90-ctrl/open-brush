// Prompt Animation panel (v3 UI, extended).
//
// A dedicated core panel (PanelType.PromptAnimation), cloned from the
// Layers panel prefab with its layer widgets stripped; every control here
// is assembled in code from widget prefabs, following the
// ScriptParametersPopUpWindow / AudioVizPopUpWindow pattern. Buttons are
// TextOptionButtons dispatched through SketchControlsScript.GlobalCommands
// (PromptAnim* commands); the speed controls are AdvancedSliders.
//
// Three tabs share the content area: Presets (32 presets, 8 per page x
// 4 pages), List (rules by layer/target, tap a row to remove it) and Path
// (record a brush-tip path for the selection/active layer, loop mode,
// face-direction toggle, path speed). Play/Clear, global speed, voice and
// keyboard stay visible under every tab.
//
// Two instances exist (basic + advanced mode, like the Keijiro panel), so
// tab/page/status state and speech-result handling are static/shared: only
// the shared handler applies a recognized prompt, and both instances show
// the same state. Highlights refresh on PromptAnimationManager.StateChanged
// plus a slow poll, because the active preset depends on the current
// selection, which changes without firing StateChanged.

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

        private const int kPresetsPerPage = 8;
        private const int kListRowsPerPage = 4;

        // 32 user-facing presets in panel order (PathFollow is the Path tab).
        private static readonly PromptAnimPreset[] kPresets =
        {
            PromptAnimPreset.Sway, PromptAnimPreset.Float,
            PromptAnimPreset.Spin, PromptAnimPreset.Pulse,
            PromptAnimPreset.Orbit, PromptAnimPreset.Reveal,
            PromptAnimPreset.Wave, PromptAnimPreset.Bounce,
            PromptAnimPreset.Pendulum, PromptAnimPreset.Jelly,
            PromptAnimPreset.ColorCycle, PromptAnimPreset.DrawReplay,
            PromptAnimPreset.ScatterGather, PromptAnimPreset.BeatReact,
            PromptAnimPreset.SpiralUp, PromptAnimPreset.FigureEight,
            PromptAnimPreset.Zigzag, PromptAnimPreset.RollerCoaster,
            PromptAnimPreset.Wind, PromptAnimPreset.Quake,
            PromptAnimPreset.Breathe, PromptAnimPreset.Twist,
            PromptAnimPreset.Droplet, PromptAnimPreset.Shatter,
            PromptAnimPreset.Melt, PromptAnimPreset.Inflate,
            PromptAnimPreset.Fade, PromptAnimPreset.Blink,
            PromptAnimPreset.Afterimage, PromptAnimPreset.BurstIn,
            PromptAnimPreset.Vortex, PromptAnimPreset.Sparkle,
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
                { PromptAnimPreset.Wave, "Wave 물결" },
                { PromptAnimPreset.Bounce, "Bounce 통통" },
                { PromptAnimPreset.Pendulum, "Pendulum 진자" },
                { PromptAnimPreset.Jelly, "Jelly 젤리" },
                { PromptAnimPreset.ColorCycle, "Color 색순환" },
                { PromptAnimPreset.DrawReplay, "Replay 다시그리기" },
                { PromptAnimPreset.ScatterGather, "Scatter 흩어모이기" },
                { PromptAnimPreset.BeatReact, "Beat 비트반응" },
                { PromptAnimPreset.SpiralUp, "Spiral 나선상승" },
                { PromptAnimPreset.FigureEight, "8자궤도" },
                { PromptAnimPreset.Zigzag, "Zigzag 지그재그" },
                { PromptAnimPreset.RollerCoaster, "Roller 롤러코스터" },
                { PromptAnimPreset.Wind, "Wind 바람" },
                { PromptAnimPreset.Quake, "Quake 지진" },
                { PromptAnimPreset.Breathe, "Breathe 숨쉬기" },
                { PromptAnimPreset.Twist, "Twist 비틀기" },
                { PromptAnimPreset.Droplet, "Droplet 물방울" },
                { PromptAnimPreset.Shatter, "Shatter 파편화" },
                { PromptAnimPreset.Melt, "Melt 녹아내림" },
                { PromptAnimPreset.Inflate, "Inflate 부풀기" },
                { PromptAnimPreset.Fade, "Fade 페이드" },
                { PromptAnimPreset.Blink, "Blink 깜빡임" },
                { PromptAnimPreset.Afterimage, "After 잔상" },
                { PromptAnimPreset.BurstIn, "Burst 폭발등장" },
                { PromptAnimPreset.Vortex, "Vortex 소용돌이" },
                { PromptAnimPreset.Sparkle, "Sparkle 별빛반짝임" },
                { PromptAnimPreset.PathFollow, "Path 경로이동" },
            };

        private enum Tab { Presets = 0, List = 1, Path = 2 }

        private static readonly List<PromptAnimationPanel> s_Instances =
            new List<PromptAnimationPanel>();
        private static bool s_SpeechSubscribed;
        private static string s_Status =
            "획을 선택하거나 활성 레이어에 프리셋을 적용하세요. 음성으로도 말할 수 있어요.";
        private static bool s_SuggestKeyboard;
        private static Tab s_Tab = Tab.Presets;
        private static int s_PresetPage;
        private static int s_ListPage;

        private readonly List<TextOptionButton> m_TabButtons =
            new List<TextOptionButton>();
        private readonly List<TextOptionButton> m_PresetButtons =
            new List<TextOptionButton>();
        private readonly List<TextOptionButton> m_ListButtons =
            new List<TextOptionButton>();
        private readonly List<GameObject> m_PresetWidgets = new List<GameObject>();
        private readonly List<GameObject> m_ListWidgets = new List<GameObject>();
        private readonly List<GameObject> m_PathWidgets = new List<GameObject>();
        private readonly List<GameObject> m_NavWidgets = new List<GameObject>();
        private TextOptionButton m_PageLabelButton;
        private TextOptionButton m_PlayButton;
        private TextOptionButton m_VoiceButton;
        private TextOptionButton m_KeyboardButton;
        private TextOptionButton m_StatusButton;
        private TextOptionButton m_PathRecordButton;
        private TextOptionButton m_PathModeButton;
        private TextOptionButton m_PathFaceButton;
        private TextOptionButton m_PathHintButton;
        private AdvancedSlider m_SpeedSlider;
        private AdvancedSlider m_PathSpeedSlider;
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
            var buttonScale = new Vector3(0.85f, 0.82f, 1f);
            var tabScale = new Vector3(0.55f, 0.75f, 1f);
            var wideScale = new Vector3(1.75f, 0.82f, 1f);

            CreateButton(parent, "Prompt Animation", "Prompt Animation",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, 0.81f, kFrontZ), new Vector3(1.85f, 0.65f, 1f));

            string[] tabLabels = { "프리셋", "목록", "경로" };
            for (int i = 0; i < tabLabels.Length; i++)
            {
                m_TabButtons.Add(CreateButton(parent, tabLabels[i],
                    tabLabels[i] + " 탭",
                    SketchControlsScript.GlobalCommands.PromptAnimTab, i,
                    new Vector3(-0.57f + i * 0.57f, 0.67f, kFrontZ), tabScale));
            }

            // Preset tab: 8 reusable slots, relabelled per page.
            for (int i = 0; i < kPresetsPerPage; i++)
            {
                float x = (i % 2 == 0) ? -0.43f : 0.43f;
                float y = 0.49f - (i / 2) * 0.16f;
                var button = CreateButton(parent, "-",
                    "선택한 획 또는 활성 레이어에 적용/해제",
                    SketchControlsScript.GlobalCommands.PromptAnimTogglePreset,
                    -1, new Vector3(x, y, kFrontZ), buttonScale);
                m_PresetButtons.Add(button);
                m_PresetWidgets.Add(button.gameObject);
            }

            // List tab: one row per rule, tap to remove.
            for (int i = 0; i < kListRowsPerPage; i++)
            {
                float y = 0.49f - i * 0.16f;
                var button = CreateButton(parent, "-",
                    "눌러서 이 애니메이션 해제",
                    SketchControlsScript.GlobalCommands.PromptAnimRemoveRule,
                    -1, new Vector3(0f, y, kFrontZ), wideScale);
                m_ListButtons.Add(button);
                m_ListWidgets.Add(button.gameObject);
            }

            // Path tab.
            m_PathRecordButton = CreateButton(parent, "경로 기록 시작",
                "선택한 획 또는 활성 레이어의 이동 경로를 브러쉬 끝으로 기록",
                SketchControlsScript.GlobalCommands.PromptAnimPathRecord, -1,
                new Vector3(0f, 0.49f, kFrontZ), wideScale);
            m_PathWidgets.Add(m_PathRecordButton.gameObject);
            m_PathModeButton = CreateButton(parent, "반복: Loop",
                "반복 / 왕복 / 1회 전환",
                SketchControlsScript.GlobalCommands.PromptAnimPathMode, -1,
                new Vector3(-0.43f, 0.33f, kFrontZ), buttonScale);
            m_PathWidgets.Add(m_PathModeButton.gameObject);
            m_PathFaceButton = CreateButton(parent, "방향 회전 OFF",
                "경로 방향으로 회전 켜기/끄기",
                SketchControlsScript.GlobalCommands.PromptAnimPathFace, -1,
                new Vector3(0.43f, 0.33f, kFrontZ), buttonScale);
            m_PathWidgets.Add(m_PathFaceButton.gameObject);
            m_PathSpeedSlider = BuildSlider(parent,
                new Vector3(0f, 0.16f, -0.04f), "Path Speed 경로속도",
                0.05f, 2f, PromptAnimationManager.Instance.PathSpeedSetting,
                value => PromptAnimationManager.Instance.SetPathSpeedSetting(value.z));
            m_PathWidgets.Add(m_PathSpeedSlider.gameObject);
            m_PathHintButton = CreateButton(parent,
                "기록 시작 후 브러쉬를 움직이고 종료를 누르세요",
                "Path hint",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, 0.0f, kFrontZ), wideScale);
            m_PathWidgets.Add(m_PathHintButton.gameObject);

            // Page navigation (preset + list tabs).
            var prevButton = CreateButton(parent, "◀ 이전", "이전 페이지",
                SketchControlsScript.GlobalCommands.PromptAnimPage, -1,
                new Vector3(-0.57f, -0.13f, kFrontZ), tabScale);
            m_NavWidgets.Add(prevButton.gameObject);
            m_PageLabelButton = CreateButton(parent, "1/4", "페이지",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, -0.13f, kFrontZ), tabScale);
            m_NavWidgets.Add(m_PageLabelButton.gameObject);
            var nextButton = CreateButton(parent, "다음 ▶", "다음 페이지",
                SketchControlsScript.GlobalCommands.PromptAnimPage, 1,
                new Vector3(0.57f, -0.13f, kFrontZ), tabScale);
            m_NavWidgets.Add(nextButton.gameObject);

            // Common controls.
            m_PlayButton = CreateButton(parent, "Play 재생", "Play / Pause",
                SketchControlsScript.GlobalCommands.PromptAnimTogglePlay, -1,
                new Vector3(-0.43f, -0.28f, kFrontZ), buttonScale);
            CreateButton(parent, "Clear All", "모든 애니메이션 지우기",
                SketchControlsScript.GlobalCommands.PromptAnimClear, -1,
                new Vector3(0.43f, -0.28f, kFrontZ), buttonScale);

            m_VoiceButton = CreateButton(parent, "Voice 음성", "음성으로 애니메이션 말하기",
                SketchControlsScript.GlobalCommands.PromptAnimVoice, -1,
                new Vector3(-0.43f, -0.43f, kFrontZ), buttonScale);
            m_KeyboardButton = CreateButton(parent, "Keyboard 키보드", "키보드로 프롬프트 입력",
                SketchControlsScript.GlobalCommands.PromptAnimKeyboard, -1,
                new Vector3(0.43f, -0.43f, kFrontZ), buttonScale);

            m_SpeedSlider = BuildSlider(parent,
                new Vector3(0f, -0.57f, -0.04f), "Speed 속도",
                0.1f, 3f,
                Mathf.Clamp(PromptAnimationManager.Instance.GlobalSpeed, 0.1f, 3f),
                value => PromptAnimationManager.Instance.SetGlobalSpeed(value.z));

            m_StatusButton = CreateButton(parent, s_Status, "Prompt Animation status",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, -0.75f, kFrontZ), new Vector3(1.85f, 1.05f, 1f));
            var statusText = m_StatusButton.GetComponentInChildren<TextMeshPro>();
            if (statusText != null)
            {
                statusText.fontSize = 5f;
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

        private AdvancedSlider BuildSlider(Transform parent, Vector3 localPosition,
            string description, float min, float max, float initial,
            UnityEngine.Events.UnityAction<Vector3> onUpdate)
        {
            GameObject instance = Instantiate(m_SliderPrefab, parent);
            instance.name = $"PromptAnim_{description}";
            instance.transform.localPosition = localPosition;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = new Vector3(0.9f, 0.9f, 0.9f);
            instance.SetActive(true);

            var slider = instance.GetComponent<AdvancedSlider>();
            slider.SliderType = SliderTypes.Float;
            slider.SetMin(min);
            slider.SetMax(max);
            slider.SetDescriptionText(description);
            slider.SetInitialValueAndUpdate(Mathf.Clamp(initial, min, max));
            slider.onUpdateValue.AddListener(onUpdate);
            slider.RegisterComponent();
            return slider;
        }

        // ---- State refresh ----

        private static int PresetPageCount =>
            (kPresets.Length + kPresetsPerPage - 1) / kPresetsPerPage;

        private void RefreshState()
        {
            if (!m_Built)
            {
                return;
            }
            var manager = PromptAnimationManager.Instance;

            for (int i = 0; i < m_TabButtons.Count; i++)
            {
                m_TabButtons[i].SetButtonSelected((int)s_Tab == i);
            }
            SetWidgetsActive(m_PresetWidgets, s_Tab == Tab.Presets);
            SetWidgetsActive(m_ListWidgets, s_Tab == Tab.List);
            SetWidgetsActive(m_PathWidgets, s_Tab == Tab.Path);
            SetWidgetsActive(m_NavWidgets, s_Tab != Tab.Path);

            // Preset page slots.
            s_PresetPage = Mathf.Clamp(s_PresetPage, 0, PresetPageCount - 1);
            for (int i = 0; i < m_PresetButtons.Count; i++)
            {
                int presetIndex = s_PresetPage * kPresetsPerPage + i;
                var button = m_PresetButtons[i];
                if (presetIndex < kPresets.Length)
                {
                    PromptAnimPreset preset = kPresets[presetIndex];
                    button.ButtonLabel = kPresetLabels[preset];
                    button.m_Command =
                        SketchControlsScript.GlobalCommands.PromptAnimTogglePreset;
                    button.SetCommandParameters((int)preset);
                    button.SetButtonSelected(
                        manager.IsPresetActiveOnSelectionOrActiveLayer(preset));
                }
                else
                {
                    button.ButtonLabel = "-";
                    button.m_Command = SketchControlsScript.GlobalCommands.Null;
                    button.SetCommandParameters(-1);
                    button.SetButtonSelected(false);
                }
            }

            // Rule list rows.
            var rules = manager.Rules;
            int listPageCount = Mathf.Max(1,
                (rules.Count + kListRowsPerPage - 1) / kListRowsPerPage);
            s_ListPage = Mathf.Clamp(s_ListPage, 0, listPageCount - 1);
            for (int i = 0; i < m_ListButtons.Count; i++)
            {
                int ruleIndex = s_ListPage * kListRowsPerPage + i;
                var button = m_ListButtons[i];
                if (ruleIndex < rules.Count)
                {
                    var rule = rules[ruleIndex];
                    string target = rule.TargetType == PromptAnimTargetType.Layer
                        ? $"레이어{rule.LayerIndex + 1}"
                        : rule.AppliedToLayer
                            ? $"레이어{rule.LayerIndex + 1}({manager.BoundStrokeCount(rule)}획)"
                            : $"획{manager.BoundStrokeCount(rule)}개";
                    string label = kPresetLabels.TryGetValue(rule.Preset, out var name)
                        ? name
                        : rule.Preset.ToString();
                    button.ButtonLabel = $"{target} · {label} ✕";
                    button.m_Command =
                        SketchControlsScript.GlobalCommands.PromptAnimRemoveRule;
                    button.SetCommandParameters(ruleIndex);
                }
                else
                {
                    button.ButtonLabel = rules.Count == 0 && i == 0
                        ? "걸린 애니메이션이 없어요"
                        : "-";
                    button.m_Command = SketchControlsScript.GlobalCommands.Null;
                    button.SetCommandParameters(-1);
                }
                button.SetButtonSelected(false);
            }

            if (m_PageLabelButton != null)
            {
                m_PageLabelButton.ButtonLabel = s_Tab == Tab.List
                    ? $"{s_ListPage + 1}/{listPageCount}"
                    : $"{s_PresetPage + 1}/{PresetPageCount}";
            }

            // Path tab.
            if (m_PathRecordButton != null)
            {
                m_PathRecordButton.ButtonLabel = manager.IsPathRecording
                    ? $"경로 기록 종료 ({manager.PathCapturePointCount}점)"
                    : "경로 기록 시작";
                m_PathRecordButton.SetButtonSelected(manager.IsPathRecording);
            }
            if (m_PathModeButton != null)
            {
                m_PathModeButton.ButtonLabel = "반복: " + PathModeLabel(manager.PathModeSetting);
            }
            if (m_PathFaceButton != null)
            {
                m_PathFaceButton.ButtonLabel =
                    manager.PathFaceSetting ? "방향 회전 ON" : "방향 회전 OFF";
                m_PathFaceButton.SetButtonSelected(manager.PathFaceSetting);
            }
            if (m_PathHintButton != null)
            {
                m_PathHintButton.ButtonLabel = manager.IsPathRecording
                    ? "브러쉬를 움직여 경로를 그리세요"
                    : manager.HasPathRuleOnSelectionOrActiveLayer()
                        ? "이 대상에 경로가 걸려 있어요"
                        : "기록 시작 후 브러쉬를 움직이고 종료를 누르세요";
            }
            SyncSlider(m_PathSpeedSlider, manager.PathSpeedSetting, 0.05f, 2f);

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
            SyncSlider(m_SpeedSlider, manager.GlobalSpeed, 0.1f, 3f);
        }

        private static void SetWidgetsActive(List<GameObject> widgets, bool active)
        {
            foreach (var widget in widgets)
            {
                if (widget != null && widget.activeSelf != active)
                {
                    widget.SetActive(active);
                }
            }
        }

        private static void SyncSlider(AdvancedSlider slider, float value,
            float min, float max)
        {
            if (slider == null)
            {
                return;
            }
            float clamped = Mathf.Clamp(value, min, max);
            if (Mathf.Abs(slider.CurrentValueAbsolute - clamped) > 0.01f)
            {
                // Does not fire onUpdateValue, so no feedback loop.
                slider.SetInitialValueAndUpdate(clamped);
            }
        }

        private static string PathModeLabel(PromptAnimPathMode mode)
        {
            switch (mode)
            {
                case PromptAnimPathMode.PingPong: return "왕복";
                case PromptAnimPathMode.Once: return "1회";
                default: return "Loop 반복";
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

        // ---- Command entry points (GlobalCommands dispatch) ----

        public static void HandleTabCommand(int tab)
        {
            s_Tab = (Tab)Mathf.Clamp(tab, 0, 2);
            RefreshAll();
        }

        public static void HandlePageCommand(int delta)
        {
            if (s_Tab == Tab.List)
            {
                int pageCount = Mathf.Max(1,
                    (PromptAnimationManager.Instance.Rules.Count +
                     kListRowsPerPage - 1) / kListRowsPerPage);
                s_ListPage = (s_ListPage + delta + pageCount) % pageCount;
            }
            else
            {
                s_PresetPage =
                    (s_PresetPage + delta + PresetPageCount) % PresetPageCount;
            }
            RefreshAll();
        }

        public static void HandleRemoveRuleCommand(int ruleIndex)
        {
            var manager = PromptAnimationManager.Instance;
            if (ruleIndex < 0 || ruleIndex >= manager.Rules.Count)
            {
                return;
            }
            string name = manager.Rules[ruleIndex].Preset.ToString();
            manager.RemoveRuleAt(ruleIndex);
            SetSharedStatus($"{name} 해제했어요.");
        }

        public static void HandlePathRecordCommand()
        {
            var manager = PromptAnimationManager.Instance;
            if (manager.IsPathRecording)
            {
                var rule = manager.EndPathCapture();
                SetSharedStatus(rule != null
                    ? $"경로 기록 완료: {rule.PathPoints.Length}점, " +
                      $"{PathModeLabel(rule.PathMode)} 재생 중이에요."
                    : "경로 점이 부족해 기록을 취소했어요. 더 움직여 주세요.");
            }
            else if (manager.BeginPathCapture())
            {
                s_Tab = Tab.Path;
                SetSharedStatus(
                    "경로 기록 중: 브러쉬 끝을 움직인 뒤 기록 종료를 누르세요.");
            }
            else
            {
                SetSharedStatus("경로를 걸 대상이 없어요. 획을 선택하거나 레이어를 확인하세요.");
            }
            RefreshAll();
        }

        public static void HandlePathModeCommand()
        {
            var mode = PromptAnimationManager.Instance.CyclePathModeSetting();
            SetSharedStatus($"경로 반복 방식: {PathModeLabel(mode)}");
        }

        public static void HandlePathFaceCommand()
        {
            bool face = PromptAnimationManager.Instance.TogglePathFaceSetting();
            SetSharedStatus(face
                ? "경로 방향 회전을 켰어요."
                : "경로 방향 회전을 껐어요.");
        }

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
            if (applied.Contains("PathRecording"))
            {
                s_Tab = Tab.Path;
                SetSharedStatus(
                    "경로 기록 중: 브러쉬 끝을 움직인 뒤 \"기록 끝\"이라고 말하세요.");
            }
            else if (applied.Contains("PathNeeded"))
            {
                s_Tab = Tab.Path;
                SetSharedStatus(
                    "이 대상에 기록된 경로가 없어요. 경로 탭에서 기록 시작을 눌러 " +
                    "브러쉬를 움직인 뒤 종료하세요.");
            }
            else if (applied.Count > 0)
            {
                SetSharedStatus($"\"{text}\" → {string.Join(", ", applied)}");
            }
            else
            {
                SetSharedStatus(
                    $"\"{text}\" → 적용할 애니메이션을 찾지 못했어요. " +
                    "예: 흔들리게, 물결, 통통, 무지개색, 경로 따라 이동해");
            }
            RefreshAll();
        }
    }
}
