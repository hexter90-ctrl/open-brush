// Physics mode panel (v4 UI, extended in v5).
//
// Dedicated core panel (PanelType.Physics), cloned from the Prompt
// Animation panel prefab; controls are assembled in code from widget
// prefabs and dispatched through SketchControlsScript.GlobalCommands
// (Physics* commands). Two instances exist (basic + advanced), so the
// status text is shared/static like the prompt panel.

using System.Collections.Generic;
using TMPro;
using UnityEngine;

namespace TiltBrush
{
    public class PhysicsModePanel : BasePanel
    {
        [SerializeField] private GameObject m_TextButtonPrefab;
        [SerializeField] private GameObject m_SliderPrefab;
        [SerializeField] private GameObject m_KeyboardPopupPrefab; // unused, prefab parity

        private static readonly List<PhysicsModePanel> s_Instances =
            new List<PhysicsModePanel>();
        private static string s_Status =
            "Drop All: 획/오브젝트가 떨어져 쌓여요. 손/컨트롤러로 밀고 그립/핀치로 집어 던지세요.";

        private TextOptionButton m_FreezeButton;
        private TextOptionButton m_FloorButton;
        private TextOptionButton m_WallsButton;
        private TextOptionButton m_HandsButton;
        private TextOptionButton m_StatusButton;
        private AdvancedSlider m_GravitySlider;
        private AdvancedSlider m_FloorSlider;
        private AdvancedSlider m_BounceSlider;
        private AdvancedSlider m_FrictionSlider;
        private AdvancedSlider m_DragSlider;
        private AdvancedSlider m_MassSlider;
        private bool m_Built;

        protected override void Awake()
        {
            base.Awake();
            s_Instances.Add(this);
            BuildWidgets();
            PhysicsModeManager.Instance.StateChanged += RefreshState;
            RefreshState();
            InvokeRepeating(nameof(RefreshState), 0.5f, 0.5f);
        }

        private void OnDestroy()
        {
            s_Instances.Remove(this);
            if (PhysicsModeManager.Instance != null)
            {
                PhysicsModeManager.Instance.StateChanged -= RefreshState;
            }
        }

        private void BuildWidgets()
        {
            if (m_TextButtonPrefab == null || m_SliderPrefab == null || m_Mesh == null)
            {
                Debug.LogError("PhysicsModePanel: widget prefabs not assigned.");
                return;
            }
            Transform parent = m_Mesh.transform;
            const float kFrontZ = -0.05f;
            var buttonScale = new Vector3(0.85f, 0.72f, 1f);
            var manager = PhysicsModeManager.Instance;

            CreateButton(parent, "Physics Mode 물리 v5", "Physics Mode",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, 0.84f, kFrontZ), new Vector3(1.85f, 0.65f, 1f));

            CreateButton(parent, "Drop All 전체", "모든 획/오브젝트에 중력 적용",
                SketchControlsScript.GlobalCommands.PhysicsDropAll, -1,
                new Vector3(-0.43f, 0.68f, kFrontZ), buttonScale);
            CreateButton(parent, "Drop Selected 선택", "선택한 획/오브젝트에만 중력 적용",
                SketchControlsScript.GlobalCommands.PhysicsDropSelected, -1,
                new Vector3(0.43f, 0.68f, kFrontZ), buttonScale);

            m_FreezeButton = CreateButton(parent, "Freeze 멈춤", "물리 멈춤/재개",
                SketchControlsScript.GlobalCommands.PhysicsToggleFreeze, -1,
                new Vector3(-0.43f, 0.535f, kFrontZ), buttonScale);
            CreateButton(parent, "Reset 원위치", "원래 위치로 되돌리기",
                SketchControlsScript.GlobalCommands.PhysicsReset, -1,
                new Vector3(0.43f, 0.535f, kFrontZ), buttonScale);

            CreateButton(parent, "Bake 굳히기", "지금 위치를 스케치에 저장 가능하게 굳히기",
                SketchControlsScript.GlobalCommands.PhysicsBake, -1,
                new Vector3(-0.43f, 0.39f, kFrontZ), buttonScale);
            m_FloorButton = CreateButton(parent, "Floor 바닥", "바닥 표시 켜기/끄기",
                SketchControlsScript.GlobalCommands.PhysicsToggleFloor, -1,
                new Vector3(0.43f, 0.39f, kFrontZ), buttonScale);

            m_WallsButton = CreateButton(parent, "Walls 벽/룸", "가디언 벽·천장 충돌 켜기/끄기",
                SketchControlsScript.GlobalCommands.PhysicsToggleWalls, -1,
                new Vector3(-0.43f, 0.245f, kFrontZ), buttonScale);
            m_HandsButton = CreateButton(parent, "Hands 손밀기", "손/컨트롤러로 밀기·집기 켜기/끄기",
                SketchControlsScript.GlobalCommands.PhysicsToggleHands, -1,
                new Vector3(0.43f, 0.245f, kFrontZ), buttonScale);

            var presetScale = new Vector3(0.42f, 0.65f, 1f);
            CreateButton(parent, "무중력", "중력 0",
                SketchControlsScript.GlobalCommands.PhysicsGravityZero, -1,
                new Vector3(-0.66f, 0.115f, kFrontZ), presetScale);
            CreateButton(parent, "달", "중력 1.6",
                SketchControlsScript.GlobalCommands.PhysicsGravityMoon, -1,
                new Vector3(-0.22f, 0.115f, kFrontZ), presetScale);
            CreateButton(parent, "지구", "중력 9.8",
                SketchControlsScript.GlobalCommands.PhysicsGravityEarth, -1,
                new Vector3(0.22f, 0.115f, kFrontZ), presetScale);
            CreateButton(parent, "역중력", "천장으로 떨어지기",
                SketchControlsScript.GlobalCommands.PhysicsGravityReverse, -1,
                new Vector3(0.66f, 0.115f, kFrontZ), presetScale);

            m_GravitySlider = BuildSlider(parent, "Gravity 중력",
                new Vector3(0f, -0.015f, -0.04f), -20f, 20f,
                manager.Gravity, value => manager.SetGravity(value));
            m_FloorSlider = BuildSlider(parent, "Floor Height 바닥 높이",
                new Vector3(0f, -0.135f, -0.04f), -2f, 1f,
                manager.FloorHeight, value => manager.SetFloorHeight(value));
            m_BounceSlider = BuildSlider(parent, "Bounce 반발",
                new Vector3(0f, -0.255f, -0.04f), 0f, 0.95f,
                manager.Restitution, value => manager.SetRestitution(value));
            m_FrictionSlider = BuildSlider(parent, "Friction 마찰",
                new Vector3(0f, -0.375f, -0.04f), 0f, 1f,
                manager.Friction, value => manager.SetFriction(value));
            m_DragSlider = BuildSlider(parent, "Air Drag 공기저항",
                new Vector3(0f, -0.495f, -0.04f), 0f, 2f,
                manager.AirDrag, value => manager.SetAirDrag(value));
            m_MassSlider = BuildSlider(parent, "Mass 질량",
                new Vector3(0f, -0.615f, -0.04f), 0.1f, 5f,
                manager.MassScale, value => manager.SetMassScale(value));

            m_StatusButton = CreateButton(parent, s_Status, "Physics status",
                SketchControlsScript.GlobalCommands.Null, -1,
                new Vector3(0f, -0.80f, kFrontZ), new Vector3(1.85f, 1.05f, 1f));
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
            instance.name = $"Physics_{label}";
            instance.transform.localPosition = localPosition;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = localScale;
            instance.SetActive(true);

            var button = instance.GetComponent<TextOptionButton>();
            button.m_Command = command;
            button.SetCommandParameters(commandParam);
            button.m_ColorSelected = new Color(0.25f, 0.8f, 0.4f, 0.9f);
            button.m_ColorDeselected = new Color(0f, 0f, 0f, 0f);
            button.ButtonLabel = label;
            button.SetDescriptionText(description);
            button.SetButtonSelected(false);
            button.RegisterComponent();
            return button;
        }

        private AdvancedSlider BuildSlider(Transform parent, string description,
            Vector3 localPosition, float min, float max, float initial,
            System.Action<float> onValue)
        {
            GameObject instance = Instantiate(m_SliderPrefab, parent);
            instance.name = $"Physics_{description}";
            instance.transform.localPosition = localPosition;
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = new Vector3(0.82f, 0.82f, 0.82f);
            instance.SetActive(true);

            var slider = instance.GetComponent<AdvancedSlider>();
            slider.SliderType = SliderTypes.Float;
            slider.SetMin(min);
            slider.SetMax(max);
            slider.SetDescriptionText(description);
            slider.SetInitialValueAndUpdate(Mathf.Clamp(initial, min, max));
            slider.onUpdateValue.AddListener(value => onValue(value.z));
            slider.RegisterComponent();
            return slider;
        }

        private void RefreshState()
        {
            if (!m_Built)
            {
                return;
            }
            var manager = PhysicsModeManager.Instance;
            if (m_FreezeButton != null)
            {
                m_FreezeButton.ButtonLabel = manager.IsRunning
                    ? "Freeze 멈춤" : "Resume 재개";
                m_FreezeButton.SetButtonSelected(manager.IsRunning);
            }
            if (m_FloorButton != null)
            {
                m_FloorButton.SetButtonSelected(manager.FloorVisible);
            }
            if (m_WallsButton != null)
            {
                m_WallsButton.SetButtonSelected(manager.WallsEnabled);
            }
            if (m_HandsButton != null)
            {
                m_HandsButton.SetButtonSelected(manager.HandsEnabled);
            }
            if (m_StatusButton != null && m_StatusButton.ButtonLabel != s_Status)
            {
                m_StatusButton.ButtonLabel = s_Status;
            }
            SyncSlider(m_GravitySlider, manager.Gravity);
            SyncSlider(m_FloorSlider, manager.FloorHeight);
            SyncSlider(m_BounceSlider, manager.Restitution);
            SyncSlider(m_FrictionSlider, manager.Friction);
            SyncSlider(m_DragSlider, manager.AirDrag);
            SyncSlider(m_MassSlider, manager.MassScale);
        }

        private static void SyncSlider(AdvancedSlider slider, float value)
        {
            if (slider != null &&
                Mathf.Abs(slider.CurrentValueAbsolute - value) > 0.01f)
            {
                slider.SetInitialValueAndUpdate(value);
            }
        }

        public static void SetSharedStatus(string status)
        {
            s_Status = status;
            foreach (var panel in s_Instances)
            {
                panel.RefreshState();
            }
        }
    }
}
