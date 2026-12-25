// TouchDesigner particle panel (PanelType.TouchDesigner = 20800).
// Cloned widget-assembly pattern from PromptAnimationPanel. The particle
// system runs independently of drawing tools: turning it on never captures
// input, so the user can keep drawing with particles live.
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
        private TextOptionButton m_OnButton;
        private TextOptionButton m_PcaButton;
        private TextOptionButton m_StatusButton;
        private bool m_Built;

        protected override void Awake()
        {
            base.Awake();
            BuildWidgets();
            TouchParticleManager.Instance.StateChanged += RefreshState;
            RefreshState();
            InvokeRepeating(nameof(RefreshState), 1f, 1f);
        }

        private void OnDestroy()
        {
            if (TouchParticleManager.Instance != null)
                TouchParticleManager.Instance.StateChanged -= RefreshState;
        }

        private void BuildWidgets()
        {
            if (m_TextButtonPrefab == null || m_SliderPrefab == null || m_Mesh == null)
            {
                Debug.LogError("TouchDesignerPanel: widget prefabs not assigned.");
                return;
            }
            Transform parent = m_Mesh.transform;
            const float z = -0.05f;
            var wide = new Vector3(1.85f, 0.65f, 1f);
            var half = new Vector3(0.85f, 0.82f, 1f);
            var third = new Vector3(0.55f, 0.75f, 1f);

            CreateButton(parent, "Touch Particles", "터치디자이너 파티클",
                SketchControlsScript.GlobalCommands.Null, -1, new Vector3(0f, 0.81f, z), wide);
            m_OnButton = CreateButton(parent, "OFF", "파티클 켜기/끄기 (드로잉 병행 가능)",
                SketchControlsScript.GlobalCommands.TouchFxToggle, -1, new Vector3(0f, 0.66f, z), wide);

            var presetScale = new Vector3(0.55f, 0.58f, 1f);
            for (int i = 0; i < TouchParticleManager.PresetLabels.Length; i++)
            {
                float x = -0.57f + (i % 3) * 0.57f;
                float y = 0.52f - (i / 3) * 0.115f;
                m_PresetButtons.Add(CreateButton(parent, TouchParticleManager.PresetLabels[i],
                    "파티클 프리셋 선택", SketchControlsScript.GlobalCommands.TouchFxPreset, i,
                    new Vector3(x, y, z), presetScale));
            }
            for (int i = 0; i < 3; i++)
            {
                m_ModeButtons.Add(CreateButton(parent, TouchParticleManager.ModeLabels[i],
                    "반응 모드", SketchControlsScript.GlobalCommands.TouchFxMode, i,
                    new Vector3(-0.57f + i * 0.57f, -0.08f, z), third));
                m_TargetButtons.Add(CreateButton(parent, TouchParticleManager.TargetLabels[i],
                    "이미터 대상", SketchControlsScript.GlobalCommands.TouchFxTarget, i,
                    new Vector3(-0.57f + i * 0.57f, -0.22f, z), third));
            }
            BuildSlider(parent, new Vector3(0f, -0.36f, -0.04f), "Amount 양",
                0.1f, 10f, 1f, v => TouchParticleManager.Instance.SetRateScale(v.z));
            BuildSlider(parent, new Vector3(0f, -0.49f, -0.04f), "Size 크기",
                0.3f, 10f, 1f, v => TouchParticleManager.Instance.SetSizeScale(v.z));
            m_PcaButton = CreateButton(parent, "PCA 인물카메라 켜기", "패스스루 카메라 권한/프레임 확인",
                SketchControlsScript.GlobalCommands.TouchFxPcaProbe, -1, new Vector3(0f, -0.58f, z), wide);
            m_StatusButton = CreateButton(parent, "", "상태",
                SketchControlsScript.GlobalCommands.Null, -1, new Vector3(0f, -0.86f, z),
                new Vector3(1.95f, 1.35f, 1f));
            var text = m_StatusButton.GetComponentInChildren<TextMeshPro>();
            if (text != null)
            {
                text.fontSize = 7f;
                text.textWrappingMode = TextWrappingModes.Normal;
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

        private void BuildSlider(Transform parent, Vector3 pos, string desc,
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
        }

        private void RefreshState()
        {
            if (!m_Built) return;
            var m = TouchParticleManager.Instance;
            m_OnButton.ButtonLabel = m.IsOn ? "ON 켜짐 (드로잉 병행)" : "OFF 꺼짐";
            m_OnButton.SetButtonSelected(m.IsOn);
            for (int i = 0; i < m_PresetButtons.Count; i++)
                m_PresetButtons[i].SetButtonSelected((int)m.Preset == i);
            for (int i = 0; i < m_ModeButtons.Count; i++)
                m_ModeButtons[i].SetButtonSelected((int)m.Mode == i);
            for (int i = 0; i < m_TargetButtons.Count; i++)
                m_TargetButtons[i].SetButtonSelected((int)m.Target == i);
            string live = m.PcaFramesFlowing
                ? $"\n프레임 OK ({m.FrameCount}) · 움직임 덩어리 {m.MotionBlobCount}개 · 칸 {m.MotionCellCount}개" +
                  (m.MotionCellCount >= 6 ? " · 인물 움직임 감지!" : " · 앞에서 움직여 보세요")
                : "";
            m_StatusButton.ButtonLabel = m.Status + "\n" + m.HandState + "\n" + m.PcaStatus + live;
        }
    }
}
