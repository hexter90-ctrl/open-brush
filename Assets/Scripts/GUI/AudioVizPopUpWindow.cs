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

        private bool m_AudioFound;
        private float m_AudioSearchTimer;
        private AdvancedSlider m_SensitivitySlider;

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
            CreateSensitivitySlider();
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
            m_SensitivitySlider.SetMin(AudioCaptureManager.kMicSensitivityGainMin);
            m_SensitivitySlider.SetMax(AudioCaptureManager.kMicSensitivityGainMax);
            m_SensitivitySlider.SetDescriptionText("Mic Sensitivity");
            m_SensitivitySlider.SetInitialValueAndUpdate(AudioCaptureManager.MicSensitivityGain);
            m_SensitivitySlider.onUpdateValue.AddListener(
                value => AudioCaptureManager.MicSensitivityGain = value.z);
            m_SensitivitySlider.InteractionEnded += () => PlayerPrefs.Save();
        }

        void Update()
        {
            BaseUpdate();
            UpdateVisuals();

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
