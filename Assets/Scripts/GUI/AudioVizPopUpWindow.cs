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

using System.Globalization;
using UnityEngine;
using TMPro;
using UnityEngine.Localization;

namespace TiltBrush
{

    public class AudioVizPopUpWindow : PopUpWindow
    {
        [SerializeField] private GameObject m_CloseButton;

        [SerializeField] private LocalizedString m_AudioFoundText;
        [SerializeField] private TextMeshPro m_StatusText;
        [SerializeField] private int m_MaxStatusLength;
        [SerializeField] private Renderer m_HintText;
        [SerializeField] private float m_AudioSearchHintDelay = 2.0f;
        [SerializeField] private GameObject m_SensitivitySliderPrefab;
        [SerializeField] private GameObject m_TextButtonPrefab;

        private bool m_AudioFound;
        private float m_AudioSearchTimer;
        private AdvancedSlider m_SensitivitySlider;
        private TextMeshPro m_SliderMinText;
        private TextMeshPro m_SliderMaxText;
        private TextMeshPro m_SliderValueText;
        private float m_LastFormattedGain = float.NaN;
        private string m_LastFormattedGainText;

        // Mic level gauge, built in code (the popup prefab has no gauge).
        // Layout (popup-local): AudioVis bar y=-0.1..0.1, gauge centered
        // y=-0.165, sensitivity slider y=-0.25, close button y=-0.5.
        private const int kGaugeSegments = 28;
        private const float kGaugeWidth = 1.1f;
        private const float kGaugeHeight = 0.06f;
        private const float kGaugeCenterY = -0.165f;
        private const float kGaugeZ = -0.04f;

        private GameObject m_GaugeRoot;
        private Renderer[] m_GaugeSegmentRenderers;
        private Material m_GaugeGreenMaterial;
        private Material m_GaugeYellowMaterial;
        private Material m_GaugeRedMaterial;
        private Material m_GaugeDarkMaterial;
        private Material m_GaugeGateMaterial;
        private Transform m_GateLine;
        private RectTransform m_GateLabel;
        private int m_GaugeLitCount = -1;

        // AGC toggle button beside the gauge (same row as the
        // "Mic Level" label), showing the live automatic gain.
        private TextOptionButton m_AgcButton;
        private string m_LastAgcLabel;
        private bool? m_LastAgcEnabled;
        private TextOptionButton m_VenueButton;
        private string m_LastVenueLabel;
        private bool? m_LastVenueEnabled;

        // Always-visible diagnostic line under the gauge: capture
        // state, raw input peak, post-gate level, gate and AGC gain.
        // A dead input path (permission denied, wedged mic, exact
        // silence) reads as a named state here instead of a silent
        // zero gauge.
        private TextMeshPro m_DiagText;
        private string m_LastDiagText;

        override public void Init(GameObject rParent, string sText)
        {
            base.Init(rParent, sText);
            m_HintText.enabled = false;
#if UNITY_ANDROID || UNITY_IOS
            TextMeshPro hintText = m_HintText.GetComponent<TextMeshPro>();
            if (hintText != null)
            {
                hintText.text = "Play audio in Open Brush";
            }
#endif
            m_AudioFound = false;
            // Explicit RECORD_AUDIO request when the popup opens; if
            // permanently denied, the diagnostic line shows the
            // settings path instead of waiting forever.
            AudioCaptureManager.EnsureMicPermission();
            CreateSensitivitySlider();
            CreateDiagLabel();
            CreateLevelGauge();
            CreateAgcButton();
            CreateVenueButton();
        }

        private void CreateSensitivitySlider()
        {
            if (m_SensitivitySlider != null || m_SensitivitySliderPrefab == null)
            {
                return;
            }
            // Same instantiation pattern as ScriptParametersPopUpWindow.
            GameObject instance = Instantiate(m_SensitivitySliderPrefab, transform);
            instance.name = "MicSensitivitySlider";
            // Layout (popup-local, root scale 1.25): title text around
            // y=0.42..0.67, AudioVis bar y=-0.1..0.1, status text
            // y=-0.34..-0.14, close button centered y=-0.5. The slider
            // sits in the status band (status text is hidden once audio
            // is found) at the close button's depth.
            instance.transform.localPosition = new Vector3(0, -0.25f, -0.04f);
            instance.transform.localScale = Vector3.one;
            instance.SetActive(true);

            m_SensitivitySlider = instance.GetComponent<AdvancedSlider>();
            m_SensitivitySlider.SliderType = SliderTypes.Float;
            // AdvancedSlider maps knob position linearly onto [Min, Max],
            // so run it in the log2(gain) domain: knob travel is then
            // logarithmic in gain (0.5x..24x, equal travel per doubling).
            // The slider's own texts would show exponents, so they are
            // rewritten as gain values in FixSensitivitySliderTexts.
            m_SensitivitySlider.SetMin(Mathf.Log(AudioCaptureManager.kMicSensitivityGainMin, 2.0f));
            m_SensitivitySlider.SetMax(Mathf.Log(AudioCaptureManager.kMicSensitivityGainMax, 2.0f));
            m_SensitivitySlider.SetDescriptionText("Mic Sensitivity");
            m_SensitivitySlider.SetInitialValueAndUpdate(
                Mathf.Log(AudioCaptureManager.MicSensitivityGain, 2.0f));
            m_SensitivitySlider.onUpdateValue.AddListener(
                value => AudioCaptureManager.MicSensitivityGain = Mathf.Pow(2.0f, value.z));
            m_SensitivitySlider.InteractionEnded += () => PlayerPrefs.Save();

            foreach (TextMeshPro text in instance.GetComponentsInChildren<TextMeshPro>(true))
            {
                if (text.gameObject.name == "MinText") { m_SliderMinText = text; }
                else if (text.gameObject.name == "MaxText") { m_SliderMaxText = text; }
                else if (text.gameObject.name == "ValueText") { m_SliderValueText = text; }
            }
            FixSensitivitySliderTexts();
        }

        private static string FormatGain(float gain)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.0}x", gain);
        }

        // The slider writes exponent values into its min/max/value texts
        // (on drag, increment buttons, limit toggles); overwrite them with
        // the actual gain. Also pulls the knob back into range after the
        // increment/decrement buttons step past an end, which
        // AdvancedSlider does not clamp itself.
        private void FixSensitivitySliderTexts()
        {
            if (m_SensitivitySlider == null)
            {
                return;
            }
            float exponent = m_SensitivitySlider.CurrentValueAbsolute;
            float clamped = Mathf.Clamp(exponent,
                m_SensitivitySlider.Min, m_SensitivitySlider.Max);
            if (!Mathf.Approximately(exponent, clamped))
            {
                m_SensitivitySlider.SetInitialValueAndUpdate(clamped);
            }
            // Matches kMicSensitivityGainMin / kMicSensitivityGainMax.
            SetTextIfChanged(m_SliderMinText, "0.5x");
            SetTextIfChanged(m_SliderMaxText, "24.0x");
            float gain = AudioCaptureManager.MicSensitivityGain;
            if (gain != m_LastFormattedGain)
            {
                m_LastFormattedGain = gain;
                m_LastFormattedGainText = FormatGain(gain);
            }
            SetTextIfChanged(m_SliderValueText, m_LastFormattedGainText);
        }

        private static void SetTextIfChanged(TextMeshPro text, string value)
        {
            if (text != null && text.text != value)
            {
                text.text = value;
            }
        }

        private void CreateLevelGauge()
        {
            if (m_GaugeRoot != null)
            {
                return;
            }

            // Same unlit-color approach as ManualColocationTool.
            Shader shader = Shader.Find("Unlit/Color");
            if (shader == null)
            {
                shader = Shader.Find("Sprites/Default");
            }
            if (shader == null)
            {
                return;
            }
            m_GaugeGreenMaterial = new Material(shader) { color = new Color(0.25f, 0.85f, 0.40f) };
            m_GaugeYellowMaterial = new Material(shader) { color = new Color(1.00f, 0.80f, 0.20f) };
            m_GaugeRedMaterial = new Material(shader) { color = new Color(1.00f, 0.30f, 0.25f) };
            m_GaugeDarkMaterial = new Material(shader) { color = new Color(0.22f, 0.24f, 0.30f) };
            m_GaugeGateMaterial = new Material(shader) { color = new Color(0.45f, 0.80f, 1.00f) };

            m_GaugeRoot = new GameObject("MicLevelGauge");
            m_GaugeRoot.layer = gameObject.layer;
            m_GaugeRoot.transform.SetParent(transform, false);
            m_GaugeRoot.transform.localPosition = new Vector3(0, kGaugeCenterY, kGaugeZ);
            m_GaugeRoot.transform.localRotation = Quaternion.identity;
            m_GaugeRoot.transform.localScale = Vector3.one;

            m_GaugeSegmentRenderers = new Renderer[kGaugeSegments];
            float step = kGaugeWidth / kGaugeSegments;
            for (int i = 0; i < kGaugeSegments; ++i)
            {
                float x = -kGaugeWidth * 0.5f + step * (i + 0.5f);
                m_GaugeSegmentRenderers[i] = CreateGaugeQuad(
                    "Segment " + i, new Vector3(x, 0, 0),
                    new Vector3(step * 0.72f, kGaugeHeight, 1), m_GaugeDarkMaterial);
            }

            // Gate marker: thin line taller than the gauge, in front of it.
            Renderer gateLine = CreateGaugeQuad(
                "GateLine", new Vector3(GateLineX(), 0, -0.005f),
                new Vector3(0.008f, kGaugeHeight * 1.5f, 1), m_GaugeGateMaterial);
            m_GateLine = gateLine.transform;

            CreateGaugeLabel("Mic Level", TextAlignmentOptions.Left,
                new Vector2(0, 0.5f), new Vector2(-kGaugeWidth * 0.5f, 0.055f),
                new Vector2(0.4f, 0.07f), 0.55f, Color.white);
            m_GateLabel = CreateGaugeLabel("Gate", TextAlignmentOptions.Center,
                new Vector2(0.5f, 1), new Vector2(GateLineX(), -0.048f),
                new Vector2(0.25f, 0.04f), 0.42f, m_GaugeGateMaterial.color);

            m_GaugeLitCount = -1;
            UpdateLevelGauge();
        }

        private Renderer CreateGaugeQuad(
            string name, Vector3 localPosition, Vector3 localScale, Material material)
        {
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = name;
            quad.layer = gameObject.layer;
            quad.transform.SetParent(m_GaugeRoot.transform, false);
            quad.transform.localPosition = localPosition;
            // The popup front faces -Z (buttons sit at z=-0.04); a default
            // quad faces +Z and would be backface-culled from the front.
            quad.transform.localRotation = Quaternion.Euler(0, 180, 0);
            quad.transform.localScale = localScale;
            Collider collider = quad.GetComponent<Collider>();
            if (collider != null)
            {
                collider.enabled = false;
                Destroy(collider);
            }
            Renderer renderer = quad.GetComponent<Renderer>();
            renderer.sharedMaterial = material;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            return renderer;
        }

        // Labels clone the status text so font/material match the popup.
        private RectTransform CreateGaugeLabel(
            string text, TextAlignmentOptions alignment, Vector2 pivot,
            Vector2 anchoredPosition, Vector2 sizeDelta, float fontSize, Color color)
        {
            if (m_StatusText == null)
            {
                return null;
            }
            GameObject label = Instantiate(m_StatusText.gameObject, m_GaugeRoot.transform);
            label.name = text + " Label";
            label.layer = gameObject.layer;
            label.SetActive(true);

            RectTransform rect = label.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = pivot;
            rect.sizeDelta = sizeDelta;
            rect.anchoredPosition = anchoredPosition;
            rect.localPosition = new Vector3(anchoredPosition.x, anchoredPosition.y, -0.005f);
            rect.localRotation = Quaternion.identity;
            rect.localScale = Vector3.one;

            TextMeshPro labelText = label.GetComponent<TextMeshPro>();
            labelText.text = text;
            labelText.alignment = alignment;
            labelText.verticalAlignment = VerticalAlignmentOptions.Middle;
            labelText.fontSize = fontSize;
            labelText.color = color;
            return rect;
        }

        private static float GateLineX()
        {
            // Effective gate: fixed threshold with AGC off, adaptive
            // (noise-floor based) threshold with AGC on.
            return -kGaugeWidth * 0.5f
                + AudioCaptureManager.EffectiveGate01 * kGaugeWidth;
        }

        // TextOptionButton toggle, same construction as
        // PromptAnimationPanel.CreateButton. Sits right of the
        // "Mic Level" label, above the gauge's right half.
        private void CreateAgcButton()
        {
            if (m_AgcButton != null || m_TextButtonPrefab == null)
            {
                return;
            }
            GameObject instance = Instantiate(m_TextButtonPrefab, transform);
            instance.name = "MicAgcToggle";
            instance.transform.localPosition =
                new Vector3(0.30f, kGaugeCenterY + 0.055f, kGaugeZ);
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = new Vector3(0.55f, 0.45f, 1f);
            instance.SetActive(true);

            m_AgcButton = instance.GetComponent<TextOptionButton>();
            m_AgcButton.m_Command =
                SketchControlsScript.GlobalCommands.ToggleMicAgc;
            m_AgcButton.SetCommandParameters(-1);
            // The widget prefab ships with transparent highlight colors.
            m_AgcButton.m_ColorSelected = new Color(0.25f, 0.8f, 0.4f, 0.9f);
            m_AgcButton.m_ColorDeselected = new Color(0f, 0f, 0f, 0f);
            m_AgcButton.SetDescriptionText(
                "AGC: quiet external sound is boosted automatically, "
                + "loud close sound is pulled down. Tap to toggle.");
            m_LastAgcLabel = null;
            UpdateAgcButton();
            UpdateVenueButton();
            // BaseButton captured its base scale / z during Awake, before
            // we positioned it; re-register so hover scaling uses our
            // transform.
            m_AgcButton.RegisterComponent();
        }

        private void UpdateAgcButton()
        {
            if (m_AgcButton == null)
            {
                return;
            }
            bool enabled = AudioCaptureManager.MicAgcEnabled;
            string label = enabled
                ? string.Format(CultureInfo.InvariantCulture,
                    "AGC {0:0.0}x ON", AudioCaptureManager.CurrentAgcGain)
                : "AGC OFF";
            if (label != m_LastAgcLabel)
            {
                m_LastAgcLabel = label;
                m_AgcButton.ButtonLabel = label;
            }
            if (m_LastAgcEnabled != enabled)
            {
                m_LastAgcEnabled = enabled;
                m_AgcButton.SetButtonSelected(enabled);
            }
        }

        // Venue-mode toggle under the sensitivity slider; the close
        // button shifts right to make room. Label shows the input path
        // actually in use (UNPROC / VOICE-REC / MIC / UNITY fallback).
        private void CreateVenueButton()
        {
            if (m_VenueButton != null || m_TextButtonPrefab == null)
            {
                return;
            }
            if (m_CloseButton != null)
            {
                Vector3 closePosition = m_CloseButton.transform.localPosition;
                closePosition.x = 0.38f;
                m_CloseButton.transform.localPosition = closePosition;
            }
            GameObject instance = Instantiate(m_TextButtonPrefab, transform);
            instance.name = "MicVenueModeToggle";
            instance.transform.localPosition =
                new Vector3(-0.18f, -0.38f, kGaugeZ);
            instance.transform.localRotation = Quaternion.identity;
            instance.transform.localScale = new Vector3(0.75f, 0.45f, 1f);
            instance.SetActive(true);

            m_VenueButton = instance.GetComponent<TextOptionButton>();
            m_VenueButton.m_Command =
                SketchControlsScript.GlobalCommands.ToggleMicVenueMode;
            m_VenueButton.SetCommandParameters(-1);
            m_VenueButton.m_ColorSelected = new Color(0.25f, 0.8f, 0.4f, 0.9f);
            m_VenueButton.m_ColorDeselected = new Color(0f, 0f, 0f, 0f);
            m_VenueButton.SetDescriptionText(
                "Venue mode: unprocessed mic input + AGC for external "
                + "sound. Off: default Unity microphone. Tap to toggle "
                + "and compare the gauge.");
            m_LastVenueLabel = null;
            UpdateVenueButton();
            m_VenueButton.RegisterComponent();
        }

        private void UpdateVenueButton()
        {
            if (m_VenueButton == null)
            {
                return;
            }
            bool enabled = AudioCaptureManager.MicVenueModeEnabled;
            string source = AudioCaptureManager.MicInputSourceLabel;
            string label = !enabled
                ? "Venue OFF"
                : string.IsNullOrEmpty(source)
                    ? "Venue ON"
                    : "Venue " + source;
            if (label != m_LastVenueLabel)
            {
                m_LastVenueLabel = label;
                m_VenueButton.ButtonLabel = label;
            }
            if (m_LastVenueEnabled != enabled)
            {
                m_LastVenueEnabled = enabled;
                m_VenueButton.SetButtonSelected(enabled);
            }
        }

        private void CreateDiagLabel()
        {
            if (m_DiagText != null || m_StatusText == null)
            {
                return;
            }
            GameObject label = Instantiate(m_StatusText.gameObject, transform);
            label.name = "MicDiag Label";
            label.layer = gameObject.layer;
            label.SetActive(true);
            RectTransform rect = label.GetComponent<RectTransform>();
            rect.anchorMin = new Vector2(0.5f, 0.5f);
            rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(1.15f, 0.045f);
            rect.anchoredPosition = new Vector2(0, -0.315f);
            rect.localPosition = new Vector3(0, -0.315f, kGaugeZ);
            rect.localRotation = Quaternion.identity;
            rect.localScale = Vector3.one;
            m_DiagText = label.GetComponent<TextMeshPro>();
            m_DiagText.alignment = TextAlignmentOptions.Center;
            m_DiagText.verticalAlignment = VerticalAlignmentOptions.Middle;
            m_DiagText.fontSize = 0.34f;
            m_DiagText.color = new Color(0.75f, 0.85f, 1.0f);
            m_LastDiagText = null;
            UpdateDiagLabel();
        }

        private void UpdateDiagLabel()
        {
            if (m_DiagText == null)
            {
                return;
            }
            string text;
            if (!AudioCaptureManager.HasMicPermission)
            {
                text = AudioCaptureManager.MicPermissionDenied
                    ? "MIC PERMISSION NEEDED: Settings > Apps > XR Brush > Permissions > Microphone"
                    : "WAITING FOR MIC PERMISSION...";
            }
            else
            {
                text = string.Format(CultureInfo.InvariantCulture,
                    "{0}  peak {1:0.0000}  lvl {2:0.00}  gate {3:0.00}  AGC {4}",
                    AudioCaptureManager.MicDiagState,
                    AudioCaptureManager.MicRawPeak,
                    AudioCaptureManager.CurrentLevel01,
                    AudioCaptureManager.EffectiveGate01,
                    AudioCaptureManager.MicAgcEnabled
                        ? string.Format(CultureInfo.InvariantCulture,
                            "{0:0.0}x", AudioCaptureManager.CurrentAgcGain)
                        : "OFF");
            }
            if (text != m_LastDiagText)
            {
                m_LastDiagText = text;
                m_DiagText.text = text;
            }
        }

        private void UpdateLevelGauge()
        {
            if (m_GaugeRoot == null)
            {
                return;
            }

            // Show the pre-gate level so the user can see noise approaching
            // the Gate line and judge sensitivity against it.
            int litCount = Mathf.Clamp(
                Mathf.RoundToInt(AudioCaptureManager.RawLevel01 * kGaugeSegments),
                0, kGaugeSegments);
            if (litCount != m_GaugeLitCount)
            {
                m_GaugeLitCount = litCount;
                for (int i = 0; i < kGaugeSegments; ++i)
                {
                    Material material = m_GaugeDarkMaterial;
                    if (i < litCount)
                    {
                        float fraction = (i + 1) / (float)kGaugeSegments;
                        material = fraction <= 0.65f ? m_GaugeGreenMaterial
                            : fraction <= 0.85f ? m_GaugeYellowMaterial
                            : m_GaugeRedMaterial;
                    }
                    m_GaugeSegmentRenderers[i].sharedMaterial = material;
                }
            }

            float gateX = GateLineX();
            if (m_GateLine != null && !Mathf.Approximately(m_GateLine.localPosition.x, gateX))
            {
                Vector3 position = m_GateLine.localPosition;
                position.x = gateX;
                m_GateLine.localPosition = position;
            }
            if (m_GateLabel != null
                && !Mathf.Approximately(m_GateLabel.anchoredPosition.x, gateX))
            {
                Vector2 anchored = m_GateLabel.anchoredPosition;
                anchored.x = gateX;
                m_GateLabel.anchoredPosition = anchored;
                Vector3 local = m_GateLabel.localPosition;
                local.x = gateX;
                m_GateLabel.localPosition = local;
            }
        }

        private void OnDestroy()
        {
            Destroy(m_GaugeGreenMaterial);
            Destroy(m_GaugeYellowMaterial);
            Destroy(m_GaugeRedMaterial);
            Destroy(m_GaugeDarkMaterial);
            Destroy(m_GaugeGateMaterial);
        }

        void Update()
        {
            BaseUpdate();
            UpdateVisuals();
            FixSensitivitySliderTexts();
            UpdateLevelGauge();
            UpdateAgcButton();
            UpdateVenueButton();
            UpdateDiagLabel();

            // Have we locked on to audio yet?
            if (!m_AudioFound)
            {
                string status = AudioCaptureManager.m_Instance.GetCaptureStatusMessage();
                if (status.Length > m_MaxStatusLength)
                {
                    m_StatusText.text = status.Substring(0, m_MaxStatusLength) + "...";
                }
                else
                {
                    m_StatusText.text = status;
                }
                if (m_AudioSearchTimer > m_AudioSearchHintDelay)
                {
                    m_HintText.enabled = true;
                }

                if (AudioCaptureManager.m_Instance.IsCapturingAudio)
                {
                    m_WindowText.text = m_AudioFoundText.GetLocalizedStringAsync().Result;
                    m_AudioSearchTimer = 0.0f;
                    m_AudioFound = true;
                    // The popup stays open so the user can adjust mic
                    // sensitivity; they close it with the close button.
                    // Status text shares its band with the slider, so
                    // hide it once it stops updating.
                    m_StatusText.gameObject.SetActive(false);
                    m_HintText.enabled = false;
                }
                m_AudioSearchTimer += Time.deltaTime;
            }
        }

        override protected void UpdateVisuals()
        {
            base.BaseUpdate();
            m_CloseButton.GetComponent<BaseButton>().UpdateVisuals();
        }

        override public bool RequestClose(bool bForceClose = false)
        {
            // The close button force-closes. Before audio is found that
            // means "cancel" and turns audio-reactive mode off. Once
            // audio is found the popup is just a settings surface, so
            // closing it must leave audio-reactive mode running.
            if (bForceClose && !m_AudioFound)
            {
                App.Instance.ToggleAudioReactiveBrushesRequest();
            }

            BaseButton closeButton = m_CloseButton.GetComponent<BaseButton>();
            closeButton.ResetState();
            closeButton.ForceDescriptionDeactivate();

            return base.RequestClose(bForceClose || m_AudioFound);
        }
    }
} // namespace TiltBrush
