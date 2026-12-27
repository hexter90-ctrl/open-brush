// TouchDesigner particle panel (PanelType.TouchDesigner = 20800).
// Paged UI: 1) on/mode/target, 2-3) presets (9 per page),
// 4) amount/size/detail, 5) gestures.
// Status is one small line at the bottom. The particle system runs
// independently of drawing tools, so drawing works with particles live.
using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace TiltBrush
{
    public class TouchDesignerPanel : BasePanel
    {
        [SerializeField] private GameObject m_TextButtonPrefab;
        [SerializeField] private GameObject m_SliderPrefab;
        [SerializeField] private GameObject m_KeyboardPopupPrefab; // unused, prefab clone compat

        private readonly List<TextOptionButton> m_PresetButtons = new List<TextOptionButton>();
        private readonly List<TextOptionButton> m_ModeButtons = new List<TextOptionButton>();
        private readonly List<TextOptionButton> m_TargetButtons = new List<TextOptionButton>();
        private readonly List<GameObject>[] m_Pages =
            { new List<GameObject>(), new List<GameObject>(),
              new List<GameObject>(), new List<GameObject>(),
              new List<GameObject>(), new List<GameObject>() };
        private readonly List<TextOptionButton> m_GestureButtons =
            new List<TextOptionButton>();
        private TextOptionButton m_GestureOnButton;
        private TextOptionButton m_OnButton;
        private TextOptionButton m_PageLabel;
        private TextOptionButton m_StyleButton;
        private TextOptionButton m_DetectButton;
        private TextOptionButton m_PaletteToggleButton;
        private TextOptionButton m_FigminButton;
        private TextOptionButton m_FigminRecordButton;
        private TextOptionButton m_FigminStopButton;
        private TextOptionButton m_FigminPlayButton;
        private TextOptionButton m_FigminModeButton;
        private TextOptionButton m_FigminStatusButton;
        private TextOptionButton m_StatusButton;
        private bool m_Built;
        private static readonly string[] PageNames =
            { "1/6 켜기·모드·대상", "2/6 프리셋 A", "3/6 프리셋 B",
              "4/6 양·크기·세부", "5/6 손가락 제스처", "6/6 객체 원격이동" };

        protected override void Awake()
        {
            base.Awake();
            BuildWidgets();
            TouchParticleManager.Instance.StateChanged += RefreshState;
            RefreshState();
            InvokeRepeating(nameof(RefreshState), 0.5f, 0.5f);
        }

        private void OnDestroy()
        {
            if (TouchParticleManager.Instance != null)
                TouchParticleManager.Instance.StateChanged -= RefreshState;
        }

        private void AddToPage(int page, Component c) => m_Pages[page].Add(c.gameObject);

        private void BuildWidgets()
        {
            if (m_TextButtonPrefab == null || m_SliderPrefab == null || m_Mesh == null)
            {
                Debug.LogError("TouchDesignerPanel: widget prefabs not assigned.");
                return;
            }
            Transform parent = m_Mesh.transform;
            const float z = -0.05f;
            var wide = new Vector3(1.85f, 0.8f, 1f);
            var third = new Vector3(0.55f, 0.9f, 1f);
            var Cmd = SketchControlsScript.GlobalCommands.Null;

            CreateButton(parent, "Touch Particles", "터치디자이너 파티클",
                Cmd, -1, new Vector3(0f, 0.82f, z), wide);

            // Page 1: on / mode / target
            m_OnButton = CreateButton(parent, "OFF", "파티클 켜기/끄기 (드로잉 병행 가능)",
                SketchControlsScript.GlobalCommands.TouchFxToggle, -1,
                new Vector3(0f, 0.58f, z), wide);
            AddToPage(0, m_OnButton);
            AddToPage(0, CreateButton(parent, "반응 모드", "소리/움직임/둘다",
                Cmd, -1, new Vector3(0f, 0.38f, z), wide));
            for (int i = 0; i < 3; i++)
            {
                var b = CreateButton(parent, TouchParticleManager.ModeLabels[i],
                    "반응 모드", SketchControlsScript.GlobalCommands.TouchFxMode, i,
                    new Vector3(-0.57f + i * 0.57f, 0.20f, z), third);
                m_ModeButtons.Add(b); AddToPage(0, b);
            }
            AddToPage(0, CreateButton(parent, "대상", "손/인물앞/전부",
                Cmd, -1, new Vector3(0f, 0.0f, z), wide));
            for (int i = 0; i < 3; i++)
            {
                var b = CreateButton(parent, TouchParticleManager.TargetLabels[i],
                    "이미터 대상", SketchControlsScript.GlobalCommands.TouchFxTarget, i,
                    new Vector3(-0.57f + i * 0.57f, -0.18f, z), third);
                m_TargetButtons.Add(b); AddToPage(0, b);
            }

            m_StyleButton = CreateButton(parent, "인물 스타일: 윤곽선",
                "윤곽선 퍼짐 / 점구름 아바타 전환",
                SketchControlsScript.GlobalCommands.TouchFxPersonStyle, -1,
                new Vector3(0f, -0.36f, z), wide);
            AddToPage(0, m_StyleButton);

            // Pages 2-3: presets split 9 + 9 (touchfx9 feedback:
            // all 18 on one page made labels huge and overlapping).
            // 3x3 grid with wide row spacing, smaller label text.
            var presetScale = new Vector3(0.55f, 0.95f, 1f);
            for (int i = 0; i < TouchParticleManager.PresetLabels.Length; i++)
            {
                int slot = i % 9;
                float x = -0.57f + (slot % 3) * 0.57f;
                float y = 0.50f - (slot / 3) * 0.30f;
                var b = CreateButton(parent, TouchParticleManager.PresetLabels[i],
                    "파티클 프리셋 선택", SketchControlsScript.GlobalCommands.TouchFxPreset, i,
                    new Vector3(x, y, z), presetScale);
                var label = b.GetComponentInChildren<TextMeshPro>();
                if (label != null)
                {
                    label.fontSize = 5.2f;
                    label.textWrappingMode = TextWrappingModes.Normal;
                }
                m_PresetButtons.Add(b); AddToPage(1 + i / 9, b);
            }

            // Page 4: amount / size / detail
            AddToPage(3, CreateButton(parent, "Amount 양 (최대 10배)", "파티클 양",
                Cmd, -1, new Vector3(0f, 0.62f, z), wide));
            AddToPage(3, BuildSlider(parent, new Vector3(0f, 0.46f, -0.04f), "Amount 양",
                0.1f, 10f, 1f, v => TouchParticleManager.Instance.SetRateScale(v.z)));
            AddToPage(3, CreateButton(parent, "Size 크기 (최대 10배)", "파티클 크기",
                Cmd, -1, new Vector3(0f, 0.28f, z), wide));
            AddToPage(3, BuildSlider(parent, new Vector3(0f, 0.12f, -0.04f), "Size 크기",
                0.3f, 10f, 1f, v => TouchParticleManager.Instance.SetSizeScale(v.z)));
            AddToPage(3, CreateButton(parent, "PCA 인물카메라 재시작",
                "패스스루 카메라 강제 재시작/권한 확인",
                SketchControlsScript.GlobalCommands.TouchFxPcaProbe, -1,
                new Vector3(0f, -0.04f, z), wide));
            m_DetectButton = CreateButton(parent, "인물인식: ML 세그멘테이션",
                "ML 인물 인식 / 움직임 차분 폴백 전환",
                SketchControlsScript.GlobalCommands.TouchFxPersonDetect, -1,
                new Vector3(0f, -0.20f, z), wide);
            AddToPage(3, m_DetectButton);
            m_PaletteToggleButton = CreateButton(parent,
                "팔레트 토글 (Y버튼/손목 아이콘): ON",
                "끄면 Y 버튼은 다시 실행(Redo), 손목 아이콘 숨김",
                SketchControlsScript.GlobalCommands.TouchFxPaletteToggle, -1,
                new Vector3(0f, -0.36f, z), wide);
            AddToPage(3, m_PaletteToggleButton);

            // Page 5: hand gestures -> preset mapping (opt-in, OFF).
            // Seven gestures now, so rows are compact to stay clear
            // of the page navigation at y=-0.52.
            m_GestureOnButton = CreateButton(parent, "제스처 입력 OFF",
                "양손 가능. 검지만=띄우기, 검지+중지=레이저, 엄지+검지=앞으로, 중지+약지 접기=소용돌이",
                SketchControlsScript.GlobalCommands.TouchFxGesture, -1,
                new Vector3(0f, 0.62f, z), wide);
            AddToPage(4, m_GestureOnButton);
            AddToPage(4, CreateButton(parent, "행 누르면 프리셋 변경 · 중지+약지 접을 땐 검지·새끼 펴기",
                "제스처별 효과 매핑 선택", Cmd, -1,
                new Vector3(0f, 0.46f, z), wide));
            var gestureRow = new Vector3(1.85f, 0.62f, 1f);
            for (int i = 0; i < TouchParticleManager.GestureLabels.Length; i++)
            {
                var b = CreateButton(parent,
                    TouchParticleManager.GestureLabels[i],
                    "이 제스처의 프리셋 바꾸기",
                    SketchControlsScript.GlobalCommands.TouchFxGestureMap, i,
                    new Vector3(0f, 0.30f - i * 0.115f, z), gestureRow);
                m_GestureButtons.Add(b); AddToPage(4, b);
            }

            // Page 6: Figmin-style remote move + motion editor for
            // the selected grouped object (opt-in, default OFF).
            // Joystick forward/back pushes/pulls along the
            // controller direction; controller movement/rotation
            // carries it remotely. Record samples pose at 30 Hz;
            // stopping auto-plays the loop (repeat or ping-pong).
            var half = new Vector3(0.88f, 0.8f, 1f);
            m_FigminButton = CreateButton(parent,
                "객체 원격이동 OFF (Figmin식)",
                "선택한 묶음 객체 단위. 조이스틱을 밀고 있을 때만 이동, 선택 중에는 평소대로 (미는 동안 컨트롤러 추종)",
                SketchControlsScript.GlobalCommands.FigminMoveToggle, -1,
                new Vector3(0f, 0.64f, z), wide);
            AddToPage(5, m_FigminButton);
            // Start and stop are separate, always-visible buttons:
            // the old single toggle relabelled itself and read as
            // "no stop button" in the headset (figmin1 feedback).
            m_FigminRecordButton = CreateButton(parent,
                "● 녹화 시작",
                "선택 있으면 선택 객체, 없으면 활성 레이어를 녹화 (레이어별 저장, 원격이동 자동 ON)",
                SketchControlsScript.GlobalCommands.FigminRecordStart, -1,
                new Vector3(-0.46f, 0.48f, z), half);
            m_FigminRecordButton.m_ColorSelected =
                new Color(0.85f, 0.15f, 0.15f, 0.95f);
            AddToPage(5, m_FigminRecordButton);
            m_FigminStopButton = CreateButton(parent,
                "■ 녹화 정지",
                "녹화를 마치고 모든 레이어 동시 재생 (선택이 풀려도 정지 가능)",
                SketchControlsScript.GlobalCommands.FigminRecordStop, -1,
                new Vector3(0.46f, 0.48f, z), half);
            m_FigminStopButton.m_ColorSelected =
                new Color(0.85f, 0.15f, 0.15f, 0.95f);
            AddToPage(5, m_FigminStopButton);
            m_FigminPlayButton = CreateButton(parent,
                "▶ 전체 재생",
                "모든 레이어 녹화 동시 재생/정지 (정지하면 시작 위치로 복귀)",
                SketchControlsScript.GlobalCommands.FigminPlayToggle, -1,
                new Vector3(-0.46f, 0.32f, z), half);
            AddToPage(5, m_FigminPlayButton);
            m_FigminModeButton = CreateButton(parent,
                "반복 재생",
                "반복(처음부터) / 왕복(앞뒤로) 전환",
                SketchControlsScript.GlobalCommands.FigminPlayMode, -1,
                new Vector3(0.46f, 0.32f, z), half);
            AddToPage(5, m_FigminModeButton);
            AddToPage(5, CreateButton(parent,
                "위 슬라이더=이동 속도 · 아래=재생 속도",
                "이동 0.2~3배, 재생 0.25~3배", Cmd, -1,
                new Vector3(0f, 0.16f, z), wide));
            AddToPage(5, BuildSlider(parent, new Vector3(0f, 0.04f, -0.04f),
                "이동 속도", 0.2f, 3f, 1f,
                v => FigminMoveManager.Instance.SetSpeedScale(v.z)));
            AddToPage(5, BuildSlider(parent, new Vector3(0f, -0.09f, -0.04f),
                "재생 속도", 0.25f, 3f, 1f,
                v => FigminMoveManager.Instance.SetPlaySpeed(v.z)));
            m_FigminStatusButton = CreateButton(parent,
                "상태: 대기 (객체를 묶어 선택하세요)",
                "녹화는 이번 세션에만 유지되고 스케치 파일에는 저장되지 않습니다",
                Cmd, -1, new Vector3(0f, -0.24f, z),
                new Vector3(1.85f, 0.95f, 1f));
            var figStatusText =
                m_FigminStatusButton.GetComponentInChildren<TextMeshPro>();
            if (figStatusText != null)
            {
                figStatusText.fontSize = 6.2f;
                figStatusText.textWrappingMode = TextWrappingModes.Normal;
                figStatusText.color = Color.white;
            }
            AddToPage(5, m_FigminStatusButton);
            AddToPage(5, CreateButton(parent, "녹화 전체 삭제",
                "레이어별 녹화와 선택 객체 녹화 모두 지우기",
                SketchControlsScript.GlobalCommands.FigminClearRecording, -1,
                new Vector3(0f, -0.38f, z), wide));

            // Page navigation (always visible)
            CreateButton(parent, "< 이전", "이전 페이지",
                SketchControlsScript.GlobalCommands.TouchFxPage, -1,
                new Vector3(-0.57f, -0.52f, z), third);
            m_PageLabel = CreateButton(parent, PageNames[0], "현재 페이지",
                Cmd, -1, new Vector3(0f, -0.52f, z), third);
            CreateButton(parent, "다음 >", "다음 페이지",
                SketchControlsScript.GlobalCommands.TouchFxPage, 1,
                new Vector3(0.57f, -0.52f, z), third);

            // Diagnostics: big, bright, inside the panel bounds.
            // touchfx5 sat at y=-0.74 in 4.5pt with no background and
            // read as blank on the headset. Never empty: seeded here
            // and set first in RefreshState.
            m_StatusButton = CreateButton(parent, "상태: 대기 중",
                "진단 상태 (인물 모드에서는 시야 아래에도 표시)", Cmd, -1,
                new Vector3(0f, -0.68f, z), new Vector3(2.0f, 0.95f, 1f));
            m_StatusButton.m_ColorSelected = new Color(0.05f, 0.25f, 0.35f, 0.95f);
            m_StatusButton.SetButtonSelected(true);
            var text = m_StatusButton.GetComponentInChildren<TextMeshPro>();
            if (text != null)
            {
                text.fontSize = 6.2f;
                text.textWrappingMode = TextWrappingModes.Normal;
                text.color = Color.white;
            }
            m_Built = true;
        }

        private TextOptionButton CreateButton(Transform parent, string label, string desc,
            SketchControlsScript.GlobalCommands command, int param, Vector3 pos, Vector3 scale)
        {
            GameObject instance = Instantiate(m_TextButtonPrefab, parent);
            instance.name = "TouchFx_" + label;
            instance.transform.localPosition = pos;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = scale;
            instance.SetActive(true);
            var button = instance.GetComponent<TextOptionButton>();
            button.m_Command = command;
            button.SetCommandParameters(param);
            button.m_ColorSelected = new Color(0.25f, 0.8f, 0.4f, 0.9f);
            button.m_ColorDeselected = new Color(0f, 0f, 0f, 0f);
            button.ButtonLabel = label;
            button.SetDescriptionText(desc);
            button.SetButtonSelected(false);
            button.RegisterComponent();
            return button;
        }

        private AdvancedSlider BuildSlider(Transform parent, Vector3 pos, string desc,
            float min, float max, float initial, UnityEngine.Events.UnityAction<Vector3> onUpdate)
        {
            GameObject instance = Instantiate(m_SliderPrefab, parent);
            instance.name = "TouchFx_" + desc;
            instance.transform.localPosition = pos;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = new Vector3(0.9f, 0.9f, 0.9f);
            instance.SetActive(true);
            var slider = instance.GetComponent<AdvancedSlider>();
            slider.SliderType = SliderTypes.Float;
            slider.SetMin(min);
            slider.SetMax(max);
            slider.SetDescriptionText(desc);
            slider.SetInitialValueAndUpdate(Mathf.Clamp(initial, min, max));
            slider.onUpdateValue.AddListener(onUpdate);
            slider.RegisterComponent();
            return slider;
        }

        private void RefreshState()
        {
            if (!m_Built) return;
            var m = TouchParticleManager.Instance;
            // Status first, isolated: a failure in any other widget
            // refresh must never leave the diagnosis blank.
            try
            {
                string diag = m.DiagStatus;
                m_StatusButton.ButtonLabel =
                    string.IsNullOrEmpty(diag) ? "상태: (진단 없음)" : diag;
                m_StatusButton.SetButtonSelected(true);
            }
            catch (System.Exception e)
            {
                m_StatusButton.ButtonLabel = "상태 오류: " + e.Message;
            }
            for (int p = 0; p < 6; p++)
                foreach (var go in m_Pages[p])
                    if (go != null) go.SetActive(p == m.PanelPage);
            m_PageLabel.ButtonLabel = PageNames[m.PanelPage];
            m_StyleButton.ButtonLabel = m.PersonStyle == TouchFxPersonStyle.Avatar
                ? "인물 스타일: 점구름 아바타" : "인물 스타일: 윤곽선";
            m_StyleButton.SetButtonSelected(
                m.PersonStyle == TouchFxPersonStyle.Avatar);
            m_OnButton.ButtonLabel = m.IsOn ? "ON 켜짐 (드로잉 병행)" : "OFF 꺼짐";
            m_OnButton.SetButtonSelected(m.IsOn);
            for (int i = 0; i < m_PresetButtons.Count; i++)
                m_PresetButtons[i].SetButtonSelected((int)m.Preset == i);
            for (int i = 0; i < m_ModeButtons.Count; i++)
                m_ModeButtons[i].SetButtonSelected((int)m.Mode == i);
            for (int i = 0; i < m_TargetButtons.Count; i++)
                m_TargetButtons[i].SetButtonSelected((int)m.Target == i);
            m_DetectButton.ButtonLabel = m.UseMlDetect
                ? "인물인식: ML 세그멘테이션" : "인물인식: 움직임 차분";
            m_DetectButton.SetButtonSelected(m.UseMlDetect);
            m_PaletteToggleButton.ButtonLabel = m.PaletteToggleEnabled
                ? "팔레트 토글 (Y버튼/손목 아이콘): ON"
                : "팔레트 토글 (Y버튼/손목 아이콘): OFF";
            m_PaletteToggleButton.SetButtonSelected(m.PaletteToggleEnabled);
            m_GestureOnButton.ButtonLabel = m.GestureEnabled
                ? "제스처 입력 ON" : "제스처 입력 OFF";
            m_GestureOnButton.SetButtonSelected(m.GestureEnabled);
            m_FigminButton.ButtonLabel = FigminMoveManager.Instance.IsOn
                ? "객체 원격이동 ON (Figmin식)"
                : "객체 원격이동 OFF (Figmin식)";
            m_FigminButton.SetButtonSelected(FigminMoveManager.Instance.IsOn);
            var fig = FigminMoveManager.Instance;
            m_FigminRecordButton.ButtonLabel = fig.IsRecording
                ? "● 녹화 중…" : "● 녹화 시작";
            m_FigminRecordButton.SetButtonSelected(fig.IsRecording);
            // Stop button glows red while recording so it cannot
            // be missed; always visible either way.
            m_FigminStopButton.ButtonLabel = fig.IsRecording
                ? "■ 녹화 정지 ← 누르기" : "■ 녹화 정지";
            m_FigminStopButton.SetButtonSelected(fig.IsRecording);
            m_FigminPlayButton.ButtonLabel = fig.IsPlaying
                ? "■ 재생 정지" : "▶ 전체 재생";
            m_FigminPlayButton.SetButtonSelected(fig.IsPlaying);
            m_FigminModeButton.ButtonLabel =
                fig.PlayMode == FigminPlayMode.Loop ? "반복 재생" : "왕복 재생";
            m_FigminModeButton.SetButtonSelected(
                fig.PlayMode == FigminPlayMode.PingPong);
            m_FigminStatusButton.ButtonLabel = fig.LiveStatus;
            m_FigminStatusButton.m_ColorSelected = fig.IsRecording
                ? new Color(0.7f, 0.1f, 0.1f, 0.95f)
                : fig.IsPlaying
                    ? new Color(0.1f, 0.45f, 0.2f, 0.95f)
                    : new Color(0.05f, 0.25f, 0.35f, 0.95f);
            m_FigminStatusButton.SetButtonSelected(true);
            for (int i = 0; i < m_GestureButtons.Count; i++)
                m_GestureButtons[i].ButtonLabel = m.GestureMappingLabel(i);
        }
    }
}
