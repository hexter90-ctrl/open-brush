// TouchDesigner-style particles (stage 2).
// Opt-in, default OFF. Emitters follow the wearer's hands (XRHandSubsystem
// palm joints, Meta aim InputDevice fallback) or tracked controllers,
// and/or person outlines ahead of the headset. No guide ring and no
// centre placeholder: person particles emit only on person-blob boundary
// cells (or fill the blob in point-cloud avatar style), on a
// world-anchored plane so they do not chase the headset or fill the
// centre of view. PCA opens the passthrough camera via Camera2
// (HEADSET_CAMERA permission). Person detection is ML segmentation
// (DeepLab v3 via TFLite, standard ops only, see PersonSegmenter.cs):
// a still person stays segmented and several people share one mask.
// Frame-difference motion detection remains as a toggleable fallback
// (still people fade into its background model). Either way the
// outline is projected onto a world-fixed plane at a fixed 1.8 m
// distance -- there is no per-person depth.
// Audio path is read-only: level comes from AudioCaptureManager.CurrentLevel01
// (verified stage4-audio-fix2 path), nothing here touches capture.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Hands;
using TMPro;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

namespace TiltBrush
{
    public enum TouchFxMode { Audio = 0, Follow = 1, Both = 2 }
    public enum TouchFxTarget { Hands = 0, Person = 1, All = 2 }
    // A: particles spread outward from the silhouette outline.
    // B: point-cloud avatar filling the whole body (Kinect/TD style).
    // B fills the ML person mask, NOT depth-camera capture: no true
    // depth (flat sheet on the world-fixed plane), detail is mask
    // resolution.
    public enum TouchFxPersonStyle { Outline = 0, Avatar = 1 }
    public enum TouchFxPreset { Firefly = 0, Flame = 1, Smoke = 2, Confetti = 3, Starlight = 4, Droplet = 5, Spark = 6, Mist = 7, Aurora = 8, Vortex = 9, Snow = 10, IceCrystal = 11, Frost = 12, IceSpark = 13, Leaves = 14, Petal = 15, Comet = 16, Streamers = 17 }

    public class TouchParticleManager : MonoBehaviour
    {
        public static readonly string[] PresetLabels =
            { "Firefly 반딧불이", "Flame 불꽃", "Smoke 연기", "Confetti 컨페티", "Starlight 별빛",
              "Droplet 물방울", "Spark 스파크", "Mist 안개", "Aurora 오로라", "Vortex 소용돌이",
              "Snow 눈송이", "Ice 얼음결정", "Frost 서리", "IceSpark 아이스",
              "Leaves 낙엽", "Petal 꽃잎", "Comet 혜성", "Streamer 리본" };
        public static readonly string[] ModeLabels =
            { "Sound 소리반응", "Follow 움직임", "Both 둘다" };
        public static readonly string[] TargetLabels =
            { "Hands 손/컨트롤러", "Person 인물앞", "All 전부" };

        private static TouchParticleManager s_Instance;
        public static TouchParticleManager Instance
        {
            get { EnsureInstance(); return s_Instance; }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatic() { s_Instance = null; }

        private static void EnsureInstance()
        {
            if (s_Instance != null) return;
            var go = new GameObject("TouchParticleManager");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<TouchParticleManager>();
        }

        public event Action StateChanged;
        public bool IsOn { get; private set; }
        public TouchFxMode Mode { get; private set; } = TouchFxMode.Both;
        public TouchFxTarget Target { get; private set; } = TouchFxTarget.Hands;
        public TouchFxPreset Preset { get; private set; } = TouchFxPreset.Firefly;
        public TouchFxPersonStyle PersonStyle { get; private set; }
        public void TogglePersonStyle()
        {
            PersonStyle = PersonStyle == TouchFxPersonStyle.Outline
                ? TouchFxPersonStyle.Avatar : TouchFxPersonStyle.Outline;
            Status = PersonStyle == TouchFxPersonStyle.Avatar
                ? "점구름 아바타: 몸 전체를 점으로 채워요 (ML 마스크, 깊이 없음)"
                : "윤곽선: 실루엣 가장자리에서 바깥으로 퍼져요";
            StateChanged?.Invoke();
        }
        public int PanelPage { get; private set; }
        public void ChangePanelPage(int delta)
        {
            PanelPage = (PanelPage + delta + 6) % 6;
            StateChanged?.Invoke();
        }

        // Hand gestures -> particle preset switch + burst at the hand.
        // Opt-in, default OFF; only fires while particles are ON.
        // Mapping is chosen on panel page 5 (tap a gesture to cycle
        // its preset). Detection is joint-distance based on
        // XRHandSubsystem (pinch / fist / open hand / index point),
        // edge-triggered with a hold requirement and cooldown so a
        // held pose fires once.
        public static readonly string[] GestureLabels =
            { "핀치", "주먹", "손펴기", "검지만 띄우기", "검지+중지 발사",
              "엄지+검지 앞으로", "중지+약지 접기 소용돌이" };
        public bool GestureEnabled { get; private set; }
        // firefly/flame/starlight/frost/spark/comet/vortex
        private readonly int[] m_GesturePreset = { 0, 1, 4, 12, 6, 16, 9 };
        public string LastGesture { get; private set; } = "없음";
        // Per-hand gesture state (0 = left, 1 = right): the left
        // hand is partly hidden behind the palette, so gestures
        // must work from either hand, and both at once.
        private readonly int[] m_GestureCandidate = { -1, -1 };
        private readonly int[] m_GestureCandidateCount = new int[2];
        private readonly int[] m_GestureActive = { -1, -1 };
        private float m_GestureCooldownUntil;
        private float m_NextGestureCheck;
        // Held gesture driving continuous particle motion, per hand:
        // fist = swirl+gather to palm, open = ring spread,
        // index only = particles hover above the fingertip,
        // index+middle = long-range laser stream,
        // thumb+index = continuous forward stream,
        // middle+ring folded (index+little out) = forward vortex.
        private readonly int[] m_GestureHeld = { -1, -1 };
        private readonly Vector3[] m_GesturePalmWorld = new Vector3[2];
        private readonly Vector3[] m_GestureIndexTipWorld = new Vector3[2];
        private readonly Vector3[] m_GesturePointDir =
            { Vector3.forward, Vector3.forward };
        private readonly float[] m_GestureEmitAccum = new float[2];
        public void ToggleGesture()
        {
            GestureEnabled = !GestureEnabled;
            for (int i = 0; i < 2; i++)
            {
                m_GestureCandidate[i] = -1;
                m_GestureActive[i] = -1;
                m_GestureHeld[i] = -1;
            }
            Status = GestureEnabled
                ? "제스처 켜짐 (양손): 검지만=띄우기, 검지+중지=레이저, 엄지+검지=앞으로, 중지+약지 접기=소용돌이"
                : "제스처 꺼짐";
            StateChanged?.Invoke();
        }
        public void CycleGesturePreset(int gesture)
        {
            if (gesture < 0 || gesture >= GestureLabels.Length) return;
            m_GesturePreset[gesture] =
                (m_GesturePreset[gesture] + 1) % PresetLabels.Length;
            StateChanged?.Invoke();
        }
        public string GestureMappingLabel(int gesture) =>
            GestureLabels[gesture] + " → " +
            PresetLabels[m_GesturePreset[gesture]];

        private bool TryJoint(XRHand hand, XRHandJointID id, out Vector3 pos)
        {
            pos = Vector3.zero;
            if (!hand.isTracked) return false;
            if (!hand.GetJoint(id).TryGetPose(out Pose pose)) return false;
            pos = pose.position; // tracking space; distances only
            return true;
        }

        // -1 none, else 0 pinch / 1 fist / 2 open /
        // 3 index only (hover) / 4 index+middle (laser) /
        // 5 thumb+index (forward stream) /
        // 6 middle+ring folded, index+little out (forward vortex).
        private int ClassifyGesture(XRHand hand, out Vector3 palmWorld,
            out Vector3 indexTipWorld, out Vector3 pointDir)
        {
            palmWorld = Vector3.zero;
            indexTipWorld = Vector3.zero;
            pointDir = Vector3.forward;
            if (!TryJoint(hand, XRHandJointID.Palm, out Vector3 palm))
                return -1;
            palmWorld = TrackingToWorld(palm);
            if (!TryJoint(hand, XRHandJointID.ThumbTip, out Vector3 thumb) ||
                !TryJoint(hand, XRHandJointID.IndexTip, out Vector3 index) ||
                !TryJoint(hand, XRHandJointID.MiddleTip, out Vector3 middle) ||
                !TryJoint(hand, XRHandJointID.RingTip, out Vector3 ring) ||
                !TryJoint(hand, XRHandJointID.LittleTip, out Vector3 little))
                return -1;
            indexTipWorld = TrackingToWorld((index + middle) * 0.5f);
            float dIndex = Vector3.Distance(index, palm);
            float dMiddle = Vector3.Distance(middle, palm);
            float dRing = Vector3.Distance(ring, palm);
            float dLittle = Vector3.Distance(little, palm);
            float dThumb = Vector3.Distance(thumb, palm);
            // Point direction from the index finger; add the middle
            // finger only when it is actually extended, so a curled
            // middle finger cannot bend the aim of the new gestures.
            Vector3 dirSum = Vector3.zero;
            if (TryJoint(hand, XRHandJointID.IndexProximal, out Vector3 prox))
                dirSum += TrackingToWorld(index) - TrackingToWorld(prox);
            if (dMiddle > 0.085f &&
                TryJoint(hand, XRHandJointID.MiddleProximal, out Vector3 mprox))
                dirSum += TrackingToWorld(middle) - TrackingToWorld(mprox);
            if (dirSum.sqrMagnitude > 0.0001f) pointDir = dirSum.normalized;
            if (Vector3.Distance(thumb, index) < 0.028f) return 0; // pinch
            bool indexOut = dIndex > 0.085f;
            bool middleOut = dMiddle > 0.085f;
            bool othersCurled = dMiddle < 0.06f && dRing < 0.06f && dLittle < 0.06f;
            // Thumb raised: tip far from the palm, thumb itself
            // straight (tip-to-metacarpal long), and clear of the
            // index tip so a resting thumb does not count.
            float thumbLen = 0f;
            if (TryJoint(hand, XRHandJointID.ThumbMetacarpal,
                    out Vector3 thumbBase))
                thumbLen = Vector3.Distance(thumb, thumbBase);
            bool thumbOut = dThumb > 0.085f && thumbLen > 0.058f &&
                Vector3.Distance(thumb, index) > 0.05f;
            // Index+middle extended together, ring/little curled: fire.
            if (indexOut && middleOut && dRing < 0.065f && dLittle < 0.065f)
                return 4; // laser
            // Middle+ring folded with index and little extended:
            // forward vortex. Checked before thumb+index so the
            // little finger decides between the two forward poses.
            if (indexOut && dMiddle < 0.06f && dRing < 0.06f &&
                dLittle > 0.07f)
            {
                indexTipWorld = TrackingToWorld(index);
                return 6; // vortex stream
            }
            // Thumb+index raised, the rest curled: particles keep
            // streaming forward from the fingertip while held.
            if (indexOut && thumbOut && othersCurled)
            {
                indexTipWorld = TrackingToWorld(index);
                return 5; // forward stream
            }
            if (indexOut && othersCurled)
            {
                indexTipWorld = TrackingToWorld(index);
                return 3; // index only: hover above the fingertip
            }
            if (dIndex < 0.06f && othersCurled) return 1; // fist
            if (dIndex > 0.085f && dMiddle > 0.085f &&
                dRing > 0.08f && dLittle > 0.07f) return 2; // open
            return -1;
        }

        private void CheckGestures()
        {
            if (!GestureEnabled || !IsOn)
            {
                m_GestureHeld[0] = m_GestureHeld[1] = -1;
                return;
            }
            if (Time.time < m_NextGestureCheck) return;
            m_NextGestureCheck = Time.time + 0.08f;
            EnsureHandSubsystem();
            // Both hands independently: left is partly behind the
            // palette, so either hand (or both) must drive gestures.
            for (int side = 0; side < 2; side++)
            {
                int found = -1;
                Vector3 palmWorld = Vector3.zero, tipWorld = Vector3.zero;
                Vector3 pointDir = Vector3.forward;
                if (m_Hands != null && m_Hands.running)
                {
                    found = ClassifyGesture(
                        side == 0 ? m_Hands.leftHand : m_Hands.rightHand,
                        out palmWorld, out tipWorld, out pointDir);
                }
                if (found >= 0)
                {
                    m_GesturePalmWorld[side] = palmWorld;
                    m_GestureIndexTipWorld[side] = tipWorld;
                    m_GesturePointDir[side] = pointDir;
                }
                if (found != m_GestureCandidate[side])
                {
                    m_GestureCandidate[side] = found;
                    m_GestureCandidateCount[side] = 1;
                    if (found < 0)
                    {
                        m_GestureActive[side] = -1;
                        m_GestureHeld[side] = -1;
                    }
                    continue;
                }
                m_GestureCandidateCount[side]++;
                if (found < 0 || m_GestureCandidateCount[side] < 2) continue;
                m_GestureHeld[side] = found; // continuous motion while held
                if (m_GestureActive[side] != found &&
                    Time.time >= m_GestureCooldownUntil)
                {
                    m_GestureActive[side] = found;
                    m_GestureCooldownUntil = Time.time + 0.8f;
                    LastGesture = (side == 0 ? "왼손 " : "오른손 ") +
                        GestureLabels[found];
                    SetPreset((TouchFxPreset)m_GesturePreset[found]);
                    if (found == 2) RingBurst(palmWorld);       // open: ring
                    else if (found == 0) Burst(palmWorld, 90, 0.9f); // pinch
                    StateChanged?.Invoke();
                }
            }
        }

        // Open hand: particles burst outward in an expanding ring
        // facing the camera, then keep spreading (operator push).
        private void RingBurst(Vector3 center)
        {
            var def = Def(Preset);
            Camera cam = App.VrSdk != null ? App.VrSdk.GetVrCamera() : Camera.main;
            Vector3 right = cam != null ? cam.transform.right : Vector3.right;
            Vector3 up = cam != null ? cam.transform.up : Vector3.up;
            for (int i = 0; i < 140; i++)
            {
                float a = i / 140f * Mathf.PI * 2f;
                Vector3 radial = right * Mathf.Cos(a) + up * Mathf.Sin(a);
                var ep = new ParticleSystem.EmitParams
                {
                    position = center + radial * 0.05f,
                    velocity = radial * UnityEngine.Random.Range(0.7f, 1.1f),
                    startLifetime = def.Life * UnityEngine.Random.Range(0.8f, 1.3f),
                    startSize = def.Size * SizeScale *
                        UnityEngine.Random.Range(0.7f, 1.4f),
                    startColor = def.Colors[UnityEngine.Random.Range(0, def.Colors.Length)],
                };
                m_Ps.Emit(ep, 1);
            }
        }

        // Continuous gesture emission, called every frame, per hand:
        // fist feeds a swirl around the palm; index only keeps a
        // hovering cluster above the fingertip (no firing);
        // index+middle fires a long-range laser stream;
        // thumb+index streams particles forward continuously;
        // middle+ring folded sends a swirling vortex forward.
        private void EmitGestureMotion(float dt)
        {
            if (!GestureEnabled) return;
            var def = Def(Preset);
            for (int side = 0; side < 2; side++)
            {
                int held = m_GestureHeld[side];
                if (held < 0) continue;
                if (held == 1) // fist: orbit feed
                {
                    m_GestureEmitAccum[side] += 160f * RateScale * dt;
                    int count = Mathf.FloorToInt(m_GestureEmitAccum[side]);
                    m_GestureEmitAccum[side] -= count;
                    Camera cam = App.VrSdk != null ? App.VrSdk.GetVrCamera() : Camera.main;
                    Vector3 right = cam != null ? cam.transform.right : Vector3.right;
                    Vector3 up = cam != null ? cam.transform.up : Vector3.up;
                    for (int i = 0; i < count; i++)
                    {
                        float a = UnityEngine.Random.value * Mathf.PI * 2f;
                        Vector3 radial = right * Mathf.Cos(a) + up * Mathf.Sin(a);
                        Vector3 tangent = Vector3.Cross(
                            cam != null ? cam.transform.forward : Vector3.forward,
                            radial).normalized;
                        var ep = new ParticleSystem.EmitParams
                        {
                            position = m_GesturePalmWorld[side] + radial * 0.28f,
                            velocity = tangent * 1.1f - radial * 0.55f,
                            startLifetime = def.Life * UnityEngine.Random.Range(0.7f, 1.2f),
                            startSize = def.Size * SizeScale *
                                UnityEngine.Random.Range(0.7f, 1.4f),
                            startColor = def.Colors[
                                UnityEngine.Random.Range(0, def.Colors.Length)],
                        };
                        m_Ps.Emit(ep, 1);
                    }
                }
                else if (held == 3) // index only: hover above fingertip
                {
                    m_GestureEmitAccum[side] += 150f * RateScale * dt;
                    int count = Mathf.FloorToInt(m_GestureEmitAccum[side]);
                    m_GestureEmitAccum[side] -= count;
                    Vector3 center = m_GestureIndexTipWorld[side] +
                        Vector3.up * 0.055f;
                    for (int i = 0; i < count; i++)
                    {
                        float a = UnityEngine.Random.value * Mathf.PI * 2f;
                        float r = UnityEngine.Random.Range(0.01f, 0.04f);
                        Vector3 offset = new Vector3(
                            Mathf.Cos(a) * r,
                            UnityEngine.Random.Range(-0.012f, 0.03f),
                            Mathf.Sin(a) * r);
                        Vector3 tangent = new Vector3(
                            -Mathf.Sin(a), 0f, Mathf.Cos(a));
                        var ep = new ParticleSystem.EmitParams
                        {
                            position = center + offset,
                            velocity = tangent * 0.22f + Vector3.up * 0.03f,
                            startLifetime = UnityEngine.Random.Range(0.5f, 0.95f),
                            startSize = def.Size * SizeScale * 0.85f *
                                UnityEngine.Random.Range(0.7f, 1.3f),
                            startColor = def.Colors[
                                UnityEngine.Random.Range(0, def.Colors.Length)],
                        };
                        m_Ps.Emit(ep, 1);
                    }
                }
                else if (held == 4) // index+middle: laser, long range
                {
                    // ~7.5 m/s for ~1.15 s reaches roughly 8 m,
                    // about 3x the old single-finger stream.
                    m_GestureEmitAccum[side] += 650f * RateScale * dt;
                    int count = Mathf.Min(
                        Mathf.FloorToInt(m_GestureEmitAccum[side]), 60);
                    m_GestureEmitAccum[side] -= count;
                    for (int i = 0; i < count; i++)
                    {
                        Color c = def.Colors[
                            UnityEngine.Random.Range(0, def.Colors.Length)];
                        var ep = new ParticleSystem.EmitParams
                        {
                            position = m_GestureIndexTipWorld[side] +
                                UnityEngine.Random.insideUnitSphere * 0.006f,
                            velocity = m_GesturePointDir[side] *
                                UnityEngine.Random.Range(6.8f, 8.2f),
                            startLifetime = UnityEngine.Random.Range(0.95f, 1.25f),
                            startSize = def.Size * SizeScale * 0.55f *
                                UnityEngine.Random.Range(0.7f, 1.2f),
                            startColor = Color.Lerp(c, Color.white, 0.35f),
                        };
                        m_Ps.Emit(ep, 1);
                    }
                }
                else if (held == 5) // thumb+index: forward stream
                {
                    // Continuous stream while held, gentler and
                    // wider than the laser: ~3.5 m/s for ~1.2 s.
                    m_GestureEmitAccum[side] += 450f * RateScale * dt;
                    int count = Mathf.Min(
                        Mathf.FloorToInt(m_GestureEmitAccum[side]), 45);
                    m_GestureEmitAccum[side] -= count;
                    for (int i = 0; i < count; i++)
                    {
                        Vector3 dir = (m_GesturePointDir[side] +
                            UnityEngine.Random.insideUnitSphere * 0.10f)
                            .normalized;
                        var ep = new ParticleSystem.EmitParams
                        {
                            position = m_GestureIndexTipWorld[side] +
                                UnityEngine.Random.insideUnitSphere * 0.008f,
                            velocity = dir *
                                UnityEngine.Random.Range(3.0f, 4.0f),
                            startLifetime = UnityEngine.Random.Range(1.0f, 1.4f),
                            startSize = def.Size * SizeScale * 0.8f *
                                UnityEngine.Random.Range(0.7f, 1.3f),
                            startColor = def.Colors[
                                UnityEngine.Random.Range(0, def.Colors.Length)],
                        };
                        m_Ps.Emit(ep, 1);
                    }
                }
                else if (held == 6) // middle+ring folded: forward vortex
                {
                    // Particles leave in a ring around the aim axis
                    // with tangential velocity, so the stream swirls
                    // as it travels forward while held. The SELECTED
                    // preset applies in full (touchfx9 feedback: not
                    // vortex-only): emission rate, lifetime, size,
                    // colors, speed/rise/spread from the preset def,
                    // and ApplyOperators adds its curl/gravity/drag
                    // plus swirl around this gesture axis.
                    m_GestureEmitAccum[side] +=
                        500f * (def.Rate / 130f) * RateScale * dt;
                    int count = Mathf.Min(
                        Mathf.FloorToInt(m_GestureEmitAccum[side]), 50);
                    m_GestureEmitAccum[side] -= count;
                    Vector3 axis = m_GesturePointDir[side];
                    Vector3 side1 = Vector3.Cross(axis, Vector3.up);
                    if (side1.sqrMagnitude < 0.001f)
                        side1 = Vector3.Cross(axis, Vector3.right);
                    side1.Normalize();
                    Vector3 side2 = Vector3.Cross(axis, side1).normalized;
                    for (int i = 0; i < count; i++)
                    {
                        float a = Time.time * 9f +
                            UnityEngine.Random.Range(-0.35f, 0.35f) +
                            i * 2.39996f; // golden-angle spread
                        Vector3 radial = side1 * Mathf.Cos(a) +
                            side2 * Mathf.Sin(a);
                        Vector3 tangent = Vector3.Cross(axis, radial)
                            .normalized;
                        float r = UnityEngine.Random.Range(0.025f, 0.055f);
                        var ep = new ParticleSystem.EmitParams
                        {
                            position = m_GestureIndexTipWorld[side] +
                                radial * r,
                            velocity = axis *
                                    UnityEngine.Random.Range(2.6f, 3.4f) +
                                tangent * 1.7f +
                                UnityEngine.Random.insideUnitSphere *
                                    def.Speed * 0.6f +
                                Vector3.up * def.Rise * 0.5f,
                            startLifetime = def.Life *
                                UnityEngine.Random.Range(0.7f, 1.3f),
                            startSize = def.Size * SizeScale * 0.85f *
                                UnityEngine.Random.Range(0.7f, 1.3f),
                            startColor = def.Colors[
                                UnityEngine.Random.Range(0, def.Colors.Length)],
                        };
                        m_Ps.Emit(ep, 1);
                    }
                }
            }
        }

        // Palette on/off: controller Y button, or a wrist-watch
        // icon on the left wrist in hand-tracking (tap it with the
        // right index fingertip). Default ON; can be turned off in
        // the panel (page 3), which restores Y = Redo and hides
        // the wrist icon. Independent of particles being on.
        public bool PaletteToggleEnabled { get; private set; } = true;
        private bool m_YButtonWasDown;
        private GameObject m_WristIcon;
        private Material m_WristIconMat;
        private TextMeshPro m_WristIconText;
        private bool m_WristPressArmed = true;
        private float m_WristPressCooldownUntil;
        public void TogglePaletteToggleFeature()
        {
            PaletteToggleEnabled = !PaletteToggleEnabled;
            PlayerPrefs.SetInt("XrBrushPaletteToggle",
                PaletteToggleEnabled ? 1 : 0);
            PlayerPrefs.Save();
            if (!PaletteToggleEnabled &&
                SketchControlsScript.m_Instance != null)
                SketchControlsScript.m_Instance.SetUserPaletteHidden(false);
            Status = PaletteToggleEnabled
                ? "팔레트 토글 켜짐: 컨트롤러 Y / 손목 아이콘 탭"
                : "팔레트 토글 꺼짐: Y 버튼은 다시 실행(Redo)";
            StateChanged?.Invoke();
        }

        private void UpdatePaletteToggle()
        {
            if (!PaletteToggleEnabled)
            {
                if (m_WristIcon != null && m_WristIcon.activeSelf)
                    m_WristIcon.SetActive(false);
                m_YButtonWasDown = false;
                return;
            }
            // Controller: physical left secondary button = Y.
            var leftDevice = InputDevices.GetDeviceAtXRNode(XRNode.LeftHand);
            bool yDown = leftDevice.isValid &&
                leftDevice.TryGetFeatureValue(
                    CommonUsages.secondaryButton, out bool y) && y &&
                ControllerTracked(true);
            if (yDown && !m_YButtonWasDown &&
                SketchControlsScript.m_Instance != null)
                SketchControlsScript.m_Instance.ToggleUserPalette();
            m_YButtonWasDown = yDown;

            // Hand tracking: watch icon on the left wrist, always
            // visible while the left hand is tracked controller-free.
            EnsureHandSubsystem();
            bool leftHand = m_Hands != null && m_Hands.running &&
                m_Hands.leftHand.isTracked && !ControllerTracked(true);
            if (!leftHand ||
                !TryJoint(m_Hands.leftHand, XRHandJointID.Wrist,
                    out Vector3 wristLocal))
            {
                if (m_WristIcon != null && m_WristIcon.activeSelf)
                    m_WristIcon.SetActive(false);
                return;
            }
            EnsureWristIcon();
            Vector3 wrist = TrackingToWorld(wristLocal);
            // Sit low on the forearm, well below the palette/toggle
            // area over the palm: the old spot (toward the fingers,
            // raised) overlapped the toggle and was hard to tap.
            Vector3 fingerDir = Vector3.forward;
            if (TryJoint(m_Hands.leftHand, XRHandJointID.IndexProximal,
                    out Vector3 proxLocal))
            {
                Vector3 toFingers = TrackingToWorld(proxLocal) - wrist;
                if (toFingers.sqrMagnitude > 0.0001f)
                    fingerDir = toFingers.normalized;
            }
            Vector3 iconPos = wrist - fingerDir * 0.065f +
                Vector3.up * 0.02f;
            m_WristIcon.transform.position = iconPos;
            Camera cam = App.VrSdk != null
                ? App.VrSdk.GetVrCamera() : Camera.main;
            if (cam != null)
                m_WristIcon.transform.rotation = Quaternion.LookRotation(
                    iconPos - cam.transform.position, Vector3.up);
            bool hidden = SketchControlsScript.m_Instance != null &&
                SketchControlsScript.m_Instance.UserPaletteHidden;
            m_WristIconMat.color = hidden
                ? new Color(0.45f, 0.45f, 0.5f, 0.92f)
                : new Color(0.1f, 0.75f, 0.7f, 0.95f);
            m_WristIconText.text = hidden ? "팔레트 OFF" : "팔레트 ON";
            if (!m_WristIcon.activeSelf) m_WristIcon.SetActive(true);

            // Tap: right index fingertip touches the icon.
            Vector3 tipLocal = Vector3.zero;
            bool rightTip = m_Hands.rightHand.isTracked &&
                TryJoint(m_Hands.rightHand, XRHandJointID.IndexTip,
                    out tipLocal);
            if (rightTip)
            {
                float dist = Vector3.Distance(
                    TrackingToWorld(tipLocal), iconPos);
                if (dist > 0.11f) m_WristPressArmed = true;
                else if (dist < 0.065f && m_WristPressArmed &&
                         Time.time >= m_WristPressCooldownUntil &&
                         SketchControlsScript.m_Instance != null)
                {
                    m_WristPressArmed = false;
                    m_WristPressCooldownUntil = Time.time + 0.6f;
                    SketchControlsScript.m_Instance.ToggleUserPalette();
                }
            }
        }

        private void EnsureWristIcon()
        {
            if (m_WristIcon != null) return;
            m_WristIcon = new GameObject("PaletteWristIcon");
            DontDestroyOnLoad(m_WristIcon);
            // Round watch-face disc generated in code.
            var tex = new Texture2D(128, 128, TextureFormat.RGBA32, false);
            for (int y = 0; y < 128; y++)
            for (int x = 0; x < 128; x++)
            {
                float dx = (x - 63.5f) / 63.5f, dy = (y - 63.5f) / 63.5f;
                float d = Mathf.Sqrt(dx * dx + dy * dy);
                Color c = d > 1f ? Color.clear
                    : d > 0.86f ? Color.white
                    : new Color(1f, 1f, 1f, 0.92f);
                tex.SetPixel(x, y, c);
            }
            tex.Apply();
            var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            quad.name = "WristDisc";
            Destroy(quad.GetComponent<Collider>());
            quad.transform.SetParent(m_WristIcon.transform, false);
            quad.transform.localScale = new Vector3(0.095f, 0.095f, 1f);
            Shader sh = Shader.Find("Sprites/Default") ??
                Shader.Find("Unlit/Color");
            m_WristIconMat = new Material(sh) { mainTexture = tex };
            quad.GetComponent<MeshRenderer>().material = m_WristIconMat;
            var textGo = new GameObject("WristText");
            textGo.transform.SetParent(m_WristIcon.transform, false);
            textGo.transform.localPosition = new Vector3(0f, 0f, -0.004f);
            m_WristIconText = textGo.AddComponent<TextMeshPro>();
            m_WristIconText.fontSize = 0.026f;
            m_WristIconText.alignment = TextAlignmentOptions.Center;
            m_WristIconText.verticalAlignment =
                VerticalAlignmentOptions.Middle;
            m_WristIconText.color = Color.white;
            m_WristIconText.rectTransform.sizeDelta =
                new Vector2(0.17f, 0.05f);
        }

        public float RateScale { get; private set; } = 1f;
        public float SizeScale { get; private set; } = 1f;
        public string Status { get; private set; } =
            "꺼짐. ON을 누르면 손에서 파티클이 나와요.\n인물앞을 누르면 자동으로 켜져요.";
        public string PcaStatus { get; private set; } = "PCA: 미확인\n인물앞 버튼을 눌러 보세요";

        private ParticleSystem m_Ps;
        private readonly float[] m_EmitAccum = new float[4];
        private readonly Vector3[] m_PrevPos = new Vector3[4];
        private readonly bool[] m_PrevValid = new bool[4];
        private readonly string[] m_HandSource = { "NO", "NO" };
        // World-fixed outline plane: set once when motion is first seen
        // (head pose at that moment), then never follows the headset.
        // Boundary cells are ray-projected from the current camera onto
        // this plane, so turning the head keeps particles on the person.
        private Vector3 m_PersonPlanePoint;
        private Vector3 m_PersonPlaneNormal = Vector3.back;
        private Vector3 m_PersonAnchorFwd = Vector3.forward;
        private bool m_PersonAnchorValid;
        private float m_LastMotionTime = -10f;
        private Material m_MatAdditive;
        private Material m_MatNormal;
        private Texture m_GlowTexture;
        private readonly Dictionary<string, Texture> m_BrushTextureCache =
            new Dictionary<string, Texture>();
        private ParticleSystem.Particle[] m_ParticleBuffer;
        private readonly List<Vector3> m_EmitterCenters = new List<Vector3>();
        private bool m_WasMotionActive;
        private float m_PrevAudio;

        // PCA motion grid (written by camera thread, read on main thread).
        // 160x120 outline grid (was 64x48): finer silhouette edge detail.
        private const int GridW = 160;
        private const int GridH = 120;
        private readonly byte[] m_Grid = new byte[GridW * GridH];
        private readonly object m_GridLock = new object();
        private readonly float[] m_Background = new float[GridW * GridH];
        private bool m_BackgroundInit;
        private readonly List<Vector2> m_MotionCells = new List<Vector2>();
        // Connected-component blobs of motion: several people in frame
        // each form a blob and get an equal share of particles. This is
        // NOT instance segmentation -- people who overlap/touch merge
        // into one blob, and a still person fades into the background.
        private readonly List<List<Vector2>> m_MotionBlobs = new List<List<Vector2>>();
        private readonly List<List<Vector2>> m_BlobCells = new List<List<Vector2>>();
        private float m_LastMotionProcess;
        private int m_FrameCount;
        private long m_LastFrameTicks;
        private volatile string m_PendingPcaStatus;
        // Diagnostics (touchfx6): every stage of the person pipeline
        // counted and shown on the panel, so one glance tells apart
        // no-permission / camera-not-open / no-frames / frame-errors /
        // ML-dead / ML-empty-mask / no-blobs. Previously the image
        // listener swallowed every exception and the status line
        // could sit blank with no clue which stage died.
        private volatile int m_ImgNullCount;
        private volatile int m_ImgErrorCount;
        private volatile string m_ImgLastError = "";
        private volatile string m_CamState = "미시작";
        private volatile string m_CamIds = "";
        private volatile string m_PermState = "미확인";
        private float m_CamStartTime = -1f;
        private float m_LastWatchdogRestart = -10f;
        private int m_WatchdogRestarts;
        private float m_MlEmptySince = -1f;
        public bool MlEmptyFallback { get; private set; }
        // Frame brightness (sampled mean luma 0-255, camera thread):
        // frames flowing but near-black means passthrough is off or
        // the wrong camera was opened -- indistinguishable from
        // "person not detected" without this number.
        private volatile float m_LumaMean = -1f;
        private float m_BlackSince = -1f;
        private int m_CamIdOverride = -1; // >=0: cycle to this id index
        private float m_LastPermRequest = -100f;
        // Head-locked diagnosis HUD, shown only in person modes so
        // the numbers are readable while looking at the person, not
        // only on the palette face behind the left hand.
        private GameObject m_Hud;
        private TextMeshPro m_HudText;
        private float m_NextHudUpdate;

        // ML segmentation: latest YUV frame copied by the camera
        // thread, inference on a worker thread, mask read on main.
        private readonly PersonSegmenter m_Segmenter = new PersonSegmenter();
        private readonly float[] m_MaskCopy =
            new float[PersonSegmenter.InputSize * PersonSegmenter.InputSize];
        private readonly object m_FrameLock = new object();
        private byte[] m_FrameY, m_FrameU, m_FrameV;
        private byte[] m_CamYReuse, m_CamUReuse, m_CamVReuse; // camera thread
        private int m_FrameYStride, m_FrameUStride, m_FrameUPixel;
        private int m_FrameVStride, m_FrameVPixel;
        private int m_FrameWidth, m_FrameHeight;
        private int m_FrameSeq;
        private Thread m_SegThread;
        private volatile bool m_SegThreadRun;
        private float m_PersonCamStartTime = -1f;
        public int MotionCellCount => m_MotionCells.Count;
        public int MotionBlobCount => m_MotionBlobs.Count;
        public int FrameCount => m_FrameCount;
        public string HandState
        {
            get
            {
                EnsureHandSubsystem();
                bool sub = m_Hands != null && m_Hands.running;
                bool l = sub && m_Hands.leftHand.isTracked;
                bool r = sub && m_Hands.rightHand.isTracked;
                return $"HAND L:{(l || m_HandSource[0] == "HAND" ? "OK" : "NO")}({m_HandSource[0]}) " +
                       $"R:{(r || m_HandSource[1] == "HAND" ? "OK" : "NO")}({m_HandSource[1]})" +
                       (sub ? "" : " 서브시스템 꺼짐");
            }
        }
        // Person detection: ML segmentation primary, motion fallback.
        public bool UseMlDetect { get; private set; } = true;
        public string MlStatus => m_Segmenter != null
            ? m_Segmenter.Status : "ML: 미초기화";
        public bool MlReady => m_Segmenter != null && m_Segmenter.Ready;
        public void TogglePersonDetect()
        {
            UseMlDetect = !UseMlDetect;
            if (UseMlDetect)
            {
                Status = "인물인식: ML 세그멘테이션\n가만히 있어도, 여러 명이어도 인식해요.";
                if (Target != TouchFxTarget.Hands && IsOn) StartSegWorker();
            }
            else
            {
                Status = "인물인식: 움직임 차분 (폴백)\n가만히 있으면 배경에 흡수돼요.";
                StopSegWorker();
            }
            m_BackgroundInit = false;
            StateChanged?.Invoke();
        }
        public string PersonState =>
            !PcaFramesFlowing ? "인물: 카메라 프레임 없음 (패스스루/권한 확인)" :
            MotionBlobCount > 0
                ? $"인물: {(UseMlDetect && MlReady ? "ML 마스크" : "움직임")} 덩어리 {MotionBlobCount}개" :
            UseMlDetect && !MlReady ? "인물: " + MlStatus :
            UseMlDetect ? "인물: ML 마스크 비어 있음 — 사람이 화면에 크게 보이게 해 보세요" :
            "인물: 움직임 없음 — 가만히 있으면 배경에 흡수돼요, 움직여 보세요";
        public bool PcaFramesFlowing =>
            m_LastFrameTicks != 0 &&
            DateTime.UtcNow.Ticks - m_LastFrameTicks < TimeSpan.TicksPerSecond;

        // One-glance diagnosis for the panel + HUD. Never empty.
        // Numbers first, ASCII labels: readable at a glance and
        // copyable into a report exactly as shown.
        public string DiagStatus
        {
            get
            {
                string frameAge = m_LastFrameTicks == 0 ? "none"
                    : $"{(DateTime.UtcNow.Ticks - m_LastFrameTicks) / (double)TimeSpan.TicksPerSecond:0.0}s";
                string line1 = Target == TouchFxTarget.Hands
                    ? HandState
                    : $"PERSON blobs={MotionBlobCount} frames={m_FrameCount} age={frameAge} luma={(m_LumaMean < 0 ? "-" : m_LumaMean.ToString("0"))}" +
                      (m_LumaMean >= 0 && m_LumaMean < 3f
                          ? " BLACK(passthrough?)" : "");
                string line2 =
                    $"perm={m_PermState} cam={m_CamState}" +
                    (m_WatchdogRestarts > 0 ? $" restart={m_WatchdogRestarts}" : "") +
                    (m_ImgErrorCount > 0
                        ? $" err={m_ImgErrorCount} {m_ImgLastError}" : "") +
                    (m_ImgNullCount > 0 ? $" null={m_ImgNullCount}" : "");
                string line3 = (!UseMlDetect
                    ? "detect=MOTION"
                    : MlStatus + (MlEmptyFallback
                        ? " +MOTION-fallback" : "")) +
                    (GestureEnabled ? $" gesture={LastGesture}" : "");
                return line1 + "\n" + line2 + "\n" + line3;
            }
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private AndroidJavaObject m_CamThread;
        private AndroidJavaObject m_CamHandler;
        private AndroidJavaObject m_CamDevice;
        private AndroidJavaObject m_CamSession;
        private AndroidJavaObject m_ImageReader;
        private bool m_CamStarting;
        private bool m_CamRunning;
#endif
        private XRHandSubsystem m_Hands;
        private readonly List<XRHandSubsystem> m_HandList = new List<XRHandSubsystem>();

        // TD-style operator parameters per preset: emission + curl-noise
        // flow + vortex + gravity + drag + additive glow + stretch trails.
        private struct PresetDef
        {
            public Color[] Colors;
            public float Size, Life, Speed, Rise, Spread, Rate;
            public float Gravity, Curl, Vortex, Drag;
            public bool Additive, Stretch;
            public string BrushTex; // Open Brush brush whose sprite texture to reuse
        }

        private static PresetDef Def(TouchFxPreset p)
        {
            switch (p)
            {
                case TouchFxPreset.Flame: return new PresetDef {
                    Colors = new[]{ new Color(1f,.45f,.1f), new Color(1f,.8f,.2f), new Color(.9f,.2f,.05f) },
                    Size=.07f, Life=.9f, Speed=.25f, Rise=.9f, Spread=.08f, Rate=170f,
                    Gravity=.4f, Curl=.5f, Vortex=0f, Drag=1.2f, Additive=true, Stretch=true, BrushTex="Embers" };
                case TouchFxPreset.Smoke: return new PresetDef {
                    Colors = new[]{ new Color(.75f,.75f,.8f,.5f), new Color(.5f,.5f,.55f,.4f) },
                    Size=.22f, Life=2.8f, Speed=.08f, Rise=.35f, Spread=.14f, Rate=55f,
                    Gravity=.08f, Curl=.35f, Vortex=0f, Drag=.6f, Additive=false, Stretch=false, BrushTex="Smoke" };
                case TouchFxPreset.Confetti: return new PresetDef {
                    Colors = new[]{ Color.red, Color.yellow, Color.cyan, Color.magenta, Color.green },
                    Size=.045f, Life=1.9f, Speed=.7f, Rise=-.2f, Spread=.3f, Rate=130f,
                    Gravity=-1.6f, Curl=.25f, Vortex=.3f, Drag=1.4f, Additive=false, Stretch=false, BrushTex="Splatter" };
                case TouchFxPreset.Starlight: return new PresetDef {
                    Colors = new[]{ new Color(1f,1f,.85f), new Color(.7f,.85f,1f), Color.white },
                    Size=.035f, Life=1.6f, Speed=.12f, Rise=.05f, Spread=.22f, Rate=110f,
                    Gravity=0f, Curl=.3f, Vortex=.15f, Drag=.8f, Additive=true, Stretch=false, BrushTex="Stars" };
                case TouchFxPreset.Droplet: return new PresetDef {
                    Colors = new[]{ new Color(.3f,.65f,1f), new Color(.6f,.85f,1f) },
                    Size=.04f, Life=1.2f, Speed=.35f, Rise=-.4f, Spread=.16f, Rate=140f,
                    Gravity=-2.6f, Curl=.1f, Vortex=0f, Drag=.3f, Additive=true, Stretch=true, BrushTex="Bubbles" };
                case TouchFxPreset.Spark: return new PresetDef {
                    Colors = new[]{ new Color(1f,.85f,.4f), new Color(1f,.55f,.15f), Color.white },
                    Size=.03f, Life=.7f, Speed=1.1f, Rise=.3f, Spread=.5f, Rate=190f,
                    Gravity=-2.2f, Curl=.15f, Vortex=0f, Drag=1.8f, Additive=true, Stretch=true, BrushTex="Embers" };
                case TouchFxPreset.Mist: return new PresetDef {
                    Colors = new[]{ new Color(.8f,.88f,1f,.32f), new Color(.65f,.75f,.95f,.26f) },
                    Size=.34f, Life=3.4f, Speed=.05f, Rise=.1f, Spread=.2f, Rate=38f,
                    Gravity=.02f, Curl=.45f, Vortex=.1f, Drag=.5f, Additive=false, Stretch=false, BrushTex="Smoke" };
                case TouchFxPreset.Aurora: return new PresetDef {
                    Colors = new[]{ new Color(.3f,1f,.65f), new Color(.35f,.7f,1f), new Color(.75f,.45f,1f) },
                    Size=.16f, Life=2.6f, Speed=.1f, Rise=.45f, Spread=.18f, Rate=80f,
                    Gravity=.12f, Curl=.8f, Vortex=.25f, Drag=.7f, Additive=true, Stretch=false, BrushTex="Plasma" };
                case TouchFxPreset.Vortex: return new PresetDef {
                    Colors = new[]{ new Color(.55f,.85f,1f), new Color(.85f,.6f,1f), Color.white },
                    Size=.05f, Life=2.0f, Speed=.2f, Rise=.25f, Spread=.12f, Rate=150f,
                    Gravity=.1f, Curl=.4f, Vortex=2.6f, Drag=.9f, Additive=true, Stretch=true, BrushTex="ChromaticWave" };
                case TouchFxPreset.Snow: return new PresetDef {
                    Colors = new[]{ Color.white, new Color(.85f,.92f,1f), new Color(.7f,.82f,1f) },
                    Size=.055f, Life=3.2f, Speed=.12f, Rise=-.05f, Spread=.25f, Rate=130f,
                    Gravity=-.55f, Curl=.55f, Vortex=.08f, Drag=1.7f, Additive=false, Stretch=false, BrushTex="Snow" };
                case TouchFxPreset.IceCrystal: return new PresetDef {
                    Colors = new[]{ new Color(.65f,.95f,1f), Color.white, new Color(.4f,.75f,1f) },
                    Size=.045f, Life=1.9f, Speed=.3f, Rise=.15f, Spread=.18f, Rate=140f,
                    Gravity=-.8f, Curl=.2f, Vortex=.45f, Drag=1.1f, Additive=true, Stretch=false, BrushTex="Snow" };
                case TouchFxPreset.Frost: return new PresetDef {
                    Colors = new[]{ new Color(.85f,.95f,1f,.5f), new Color(.65f,.85f,1f,.4f) },
                    Size=.2f, Life=3.0f, Speed=.06f, Rise=.04f, Spread=.2f, Rate=55f,
                    Gravity=-.05f, Curl=.65f, Vortex=.12f, Drag=.6f, Additive=true, Stretch=false, BrushTex="Snow" };
                case TouchFxPreset.IceSpark: return new PresetDef {
                    Colors = new[]{ Color.white, new Color(.6f,.92f,1f), new Color(.35f,.7f,1f) },
                    Size=.03f, Life=.85f, Speed=1.25f, Rise=.25f, Spread=.5f, Rate=200f,
                    Gravity=-1.9f, Curl=.12f, Vortex=0f, Drag=1.7f, Additive=true, Stretch=true, BrushTex="Electricity" };
                case TouchFxPreset.Leaves: return new PresetDef {
                    Colors = new[]{ new Color(.85f,.5f,.15f), new Color(.65f,.75f,.25f), new Color(.9f,.7f,.2f) },
                    Size=.07f, Life=3.0f, Speed=.2f, Rise=-.1f, Spread=.25f, Rate=90f,
                    Gravity=-.7f, Curl=.7f, Vortex=.2f, Drag=1.8f, Additive=false, Stretch=false, BrushTex="Leaves" };
                case TouchFxPreset.Petal: return new PresetDef {
                    Colors = new[]{ new Color(1f,.75f,.85f), new Color(1f,.6f,.75f), Color.white },
                    Size=.06f, Life=2.8f, Speed=.15f, Rise=.05f, Spread=.22f, Rate=95f,
                    Gravity=-.45f, Curl=.65f, Vortex=.3f, Drag=1.6f, Additive=false, Stretch=false, BrushTex="Petal" };
                case TouchFxPreset.Comet: return new PresetDef {
                    Colors = new[]{ new Color(.7f,.9f,1f), Color.white, new Color(.45f,.65f,1f) },
                    Size=.05f, Life=1.4f, Speed=.9f, Rise=.2f, Spread=.3f, Rate=150f,
                    Gravity=-.6f, Curl=.25f, Vortex=.2f, Drag=1.2f, Additive=true, Stretch=true, BrushTex="Comet" };
                case TouchFxPreset.Streamers: return new PresetDef {
                    Colors = new[]{ Color.red, Color.yellow, Color.cyan, Color.magenta, Color.green },
                    Size=.05f, Life=2.2f, Speed=.55f, Rise=.35f, Spread=.3f, Rate=120f,
                    Gravity=-1.1f, Curl=.6f, Vortex=.5f, Drag=1.3f, Additive=true, Stretch=true, BrushTex="Streamers" };
                default: return new PresetDef {
                    Colors = new[]{ new Color(.75f,1f,.45f), new Color(1f,.95f,.55f) },
                    Size=.045f, Life=2.4f, Speed=.16f, Rise=.12f, Spread=.2f, Rate=90f,
                    Gravity=0f, Curl=.55f, Vortex=.1f, Drag=.8f, Additive=true, Stretch=false, BrushTex="Light" };
            }
        }

        private void Awake()
        {
            if (s_Instance != null && s_Instance != this) { Destroy(gameObject); return; }
            s_Instance = this;
            PaletteToggleEnabled =
                PlayerPrefs.GetInt("XrBrushPaletteToggle", 1) != 0;
            BuildParticleSystem();
        }

        private void BuildParticleSystem()
        {
            var go = new GameObject("TouchFxParticles");
            go.transform.SetParent(transform, false);
            m_Ps = go.AddComponent<ParticleSystem>();
            var main = m_Ps.main;
            main.loop = true;
            main.playOnAwake = false;
            main.maxParticles = 6000; // Quest budget, drawing in parallel
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = 2f;
            main.startSpeed = 0f;
            main.startSize = 0.04f;
            var emission = m_Ps.emission;
            emission.enabled = false; // manual Emit only
            var shape = m_Ps.shape;
            shape.enabled = false;

            // Soft round glow sprite generated in code (no external asset,
            // no license issue): radial falloff instead of square chunks.
            var tex = new Texture2D(64, 64, TextureFormat.RGBA32, false);
            for (int y = 0; y < 64; y++)
            for (int x = 0; x < 64; x++)
            {
                float dx = (x - 31.5f) / 31.5f, dy = (y - 31.5f) / 31.5f;
                float d = Mathf.Clamp01(1f - Mathf.Sqrt(dx * dx + dy * dy));
                float a = Mathf.Pow(d, 2.2f);
                tex.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
            tex.Apply();
            Shader additive = Shader.Find("Legacy Shaders/Particles/Additive")
                ?? Shader.Find("Particles/Standard Unlit") ?? Shader.Find("Sprites/Default");
            Shader normal = Shader.Find("Legacy Shaders/Particles/Alpha Blended")
                ?? Shader.Find("Sprites/Default");
            m_GlowTexture = tex;
            m_MatAdditive = new Material(additive) { mainTexture = tex };
            m_MatNormal = new Material(normal) { mainTexture = tex };
            if (m_MatAdditive.HasProperty("_TintColor"))
                m_MatAdditive.SetColor("_TintColor", new Color(.5f, .5f, .5f, .5f));

            var renderer = go.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.Billboard;
            renderer.material = m_MatAdditive;
            renderer.sortingOrder = 10;

            // Alpha + size decay over lifetime (fade in/out, shrink).
            var col = m_Ps.colorOverLifetime;
            col.enabled = true;
            var grad = new Gradient();
            grad.SetKeys(
                new[]{ new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                new[]{ new GradientAlphaKey(0f, 0f), new GradientAlphaKey(1f, 0.18f),
                       new GradientAlphaKey(0.85f, 0.6f), new GradientAlphaKey(0f, 1f) });
            col.color = new ParticleSystem.MinMaxGradient(grad);
            var sol = m_Ps.sizeOverLifetime;
            sol.enabled = true;
            sol.size = new ParticleSystem.MinMaxCurve(1f,
                new AnimationCurve(
                    new Keyframe(0f, 0.55f), new Keyframe(0.25f, 1f),
                    new Keyframe(0.7f, 0.9f), new Keyframe(1f, 0.25f)));

            m_ParticleBuffer = new ParticleSystem.Particle[6000];
            m_Ps.Play();
            ApplyPresetVisuals();
        }

        private void ApplyPresetVisuals()
        {
            if (m_Ps == null) return;
            var def = Def(Preset);
            var renderer = m_Ps.GetComponent<ParticleSystemRenderer>();
            renderer.material = def.Additive ? m_MatAdditive : m_MatNormal;
            renderer.renderMode = def.Stretch
                ? ParticleSystemRenderMode.Stretch
                : ParticleSystemRenderMode.Billboard;
            if (def.Stretch)
            {
                renderer.velocityScale = 0.35f; // trail-like streaks
                renderer.lengthScale = 1.6f;
            }
            // Reuse Open Brush's own particle-brush sprite textures
            // (Stars/Embers/Bubbles/Snow/...; Apache-2.0 project assets,
            // already in the app -- no download, no extra license).
            Texture brushTex = GetBrushTexture(def.BrushTex);
            Texture use = brushTex != null ? brushTex : m_GlowTexture;
            m_MatAdditive.mainTexture = use;
            m_MatNormal.mainTexture = use;
        }

        private Texture GetBrushTexture(string durableName)
        {
            if (string.IsNullOrEmpty(durableName)) return null;
            if (m_BrushTextureCache.TryGetValue(durableName, out Texture cached))
                return cached;
            Texture found = null;
            try
            {
                if (BrushCatalog.m_Instance != null && BrushCatalog.m_Instance.AllBrushes != null)
                {
                    foreach (var brush in BrushCatalog.m_Instance.AllBrushes)
                    {
                        if (brush == null || brush.DurableName != durableName) continue;
                        Material mat = brush.Material;
                        if (mat != null)
                        {
                            found = mat.mainTexture;
                            if (found == null && mat.HasProperty("_MainTex"))
                                found = mat.GetTexture("_MainTex");
                            if (found == null && mat.HasProperty("_BaseMap"))
                                found = mat.GetTexture("_BaseMap");
                        }
                        break;
                    }
                }
            }
            catch { found = null; }
            m_BrushTextureCache[durableName] = found;
            return found;
        }

        // TD-style operators applied per frame to live particles:
        // curl-noise flow, vortex around nearest emitter, gravity, drag.
        private void ApplyOperators(float dt)
        {
            var def = Def(Preset);
            bool gestureForce = GestureEnabled &&
                (m_GestureHeld[0] == 1 || m_GestureHeld[0] == 2 ||
                 m_GestureHeld[0] == 6 ||
                 m_GestureHeld[1] == 1 || m_GestureHeld[1] == 2 ||
                 m_GestureHeld[1] == 6);
            if (!gestureForce && def.Curl <= 0f && def.Vortex <= 0f &&
                def.Gravity == 0f && def.Drag <= 0f)
                return;
            int count = m_Ps.GetParticles(m_ParticleBuffer);
            float t = Time.time;
            float dragFactor = Mathf.Exp(-def.Drag * dt);
            for (int i = 0; i < count; i++)
            {
                Vector3 pos = m_ParticleBuffer[i].position;
                Vector3 vel = m_ParticleBuffer[i].velocity;
                if (def.Curl > 0f)
                {
                    // Divergence-free-ish trig field (cheap curl approx).
                    var flow = new Vector3(
                        Mathf.Sin(pos.y * 3.1f + t * 0.9f) + Mathf.Cos(pos.z * 2.3f - t * 0.7f),
                        Mathf.Sin(pos.z * 2.7f + t * 0.8f) + Mathf.Cos(pos.x * 3.3f + t * 0.6f),
                        Mathf.Sin(pos.x * 2.9f - t * 0.75f) + Mathf.Cos(pos.y * 2.5f + t * 0.85f));
                    vel += flow * (def.Curl * 0.35f * dt);
                }
                if (def.Vortex > 0f && m_EmitterCenters.Count > 0)
                {
                    Vector3 center = m_EmitterCenters[0];
                    float best = float.MaxValue;
                    foreach (var c in m_EmitterCenters)
                    {
                        float d = (pos - c).sqrMagnitude;
                        if (d < best) { best = d; center = c; }
                    }
                    Vector3 radial = pos - center; radial.y = 0f;
                    if (radial.sqrMagnitude > 0.0004f)
                    {
                        Vector3 tangent = Vector3.Cross(Vector3.up, radial.normalized);
                        vel += tangent * (def.Vortex * 0.55f * dt);
                        vel += -radial.normalized * (def.Vortex * 0.12f * dt);
                    }
                }
                vel.y += def.Gravity * dt;
                if (gestureForce)
                {
                    for (int side = 0; side < 2; side++)
                    {
                        int held = m_GestureHeld[side];
                        if (held == 6)
                        {
                            // Forward vortex: keep swirling around
                            // the gesture aim axis (line through the
                            // fingertip) while the preset's own
                            // curl/gravity/drag also apply above.
                            Vector3 axis = m_GesturePointDir[side];
                            Vector3 rel = pos - m_GestureIndexTipWorld[side];
                            float along = Vector3.Dot(rel, axis);
                            if (along < -0.1f || along > 4f) continue;
                            Vector3 radialVec = rel - axis * along;
                            float rDist = radialVec.magnitude;
                            if (rDist < 0.01f || rDist > 0.6f) continue;
                            Vector3 tangent = Vector3.Cross(
                                axis, radialVec / rDist).normalized;
                            vel += tangent * (2.4f * dt) +
                                   axis * (0.8f * dt);
                            continue;
                        }
                        if (held != 1 && held != 2) continue;
                        Vector3 toPalm = m_GesturePalmWorld[side] - pos;
                        float dist = toPalm.magnitude;
                        if (dist <= 0.02f || dist >= 0.9f) continue;
                        Vector3 dir = toPalm / dist;
                        if (held == 1)
                        {
                            // Fist: swirl around + gather to centre.
                            Vector3 tangent = Vector3.Cross(
                                Vector3.up, dir).normalized;
                            vel += tangent * (2.2f * dt) +
                                   dir * (1.6f * dt);
                        }
                        else
                        {
                            // Open: keep spreading outward in a ring.
                            vel += -dir * (1.4f * dt);
                        }
                    }
                }
                vel *= dragFactor;
                m_ParticleBuffer[i].velocity = vel;
            }
            m_Ps.SetParticles(m_ParticleBuffer, count);
        }

        private void Burst(Vector3 center, int count, float power)
        {
            var def = Def(Preset);
            for (int i = 0; i < count; i++)
            {
                var ep = new ParticleSystem.EmitParams
                {
                    position = center + UnityEngine.Random.insideUnitSphere * 0.08f,
                    velocity = UnityEngine.Random.insideUnitSphere * power
                        + Vector3.up * def.Rise * 0.5f,
                    startLifetime = def.Life * UnityEngine.Random.Range(0.7f, 1.4f),
                    startSize = def.Size * SizeScale * 1.4f
                        * UnityEngine.Random.Range(0.7f, 1.5f),
                    startColor = def.Colors[UnityEngine.Random.Range(0, def.Colors.Length)],
                };
                m_Ps.Emit(ep, 1);
            }
        }

        public void SetOn(bool on)
        {
            IsOn = on;
            if (!on)
            {
                if (m_Ps != null) m_Ps.Clear();
                StopSegWorker();
                StopPcaCamera();
                m_PersonAnchorValid = false; m_LastMotionTime = -10f;
            }
            Status = on
                ? "켜짐. 손을 움직여 보세요.\n소리 모드는 오디오 반응도 켜야 해요."
                : "꺼짐.";
            StateChanged?.Invoke();
        }

        public void SetMode(TouchFxMode m) { Mode = m; StateChanged?.Invoke(); }
        public void SetTarget(TouchFxTarget t)
        {
            Target = t;
            if (t != TouchFxTarget.Hands)
            {
                // Stage 1 trap: Person selected but particles still OFF
                // looked like "nothing happens". Auto-on fixes that.
                if (!IsOn) SetOn(true);
                Status = UseMlDetect
                    ? "인물앞 켜짐 (ML 인식). 링은 없어요.\n앞사람 윤곽에 파티클이 붙어요. 가만히 있어도 돼요."
                    : "인물앞 켜짐 (움직임 인식). 링은 없어요.\n앞사람이 움직이면 그 윤곽 가장자리에만 파티클이 붙어요.";
                m_PersonCamStartTime = Time.time;
                if (UseMlDetect) StartSegWorker();
                ProbePca(requestPermission: true);
            }
            else
            {
                StopSegWorker();
                StopPcaCamera();
                m_PersonAnchorValid = false; m_LastMotionTime = -10f;
            }
            StateChanged?.Invoke();
        }
        public void SetPreset(TouchFxPreset p)
        {
            Preset = p;
            ApplyPresetVisuals();
            if (IsOn) foreach (var c in m_EmitterCenters) Burst(c, 60, 0.7f);
            StateChanged?.Invoke();
        }
        public void SetRateScale(float v) { RateScale = Mathf.Clamp(v, 0.1f, 10f); }
        public void SetSizeScale(float v) { SizeScale = Mathf.Clamp(v, 0.3f, 10f); }

        // ML worker: init on the main thread (Java objects), inference
        // on a background thread so drawing never waits on the model.
        private void StartSegWorker()
        {
            if (m_SegThread != null && m_SegThread.IsAlive) return;
            if (!m_Segmenter.Init())
            {
                // Status carries the reason; motion fallback takes over
                // in ProcessPerson and the panel shows why.
                StateChanged?.Invoke();
                return;
            }
            m_SegThreadRun = true;
            m_SegThread = new Thread(SegWorkerLoop)
            {
                IsBackground = true,
                Name = "XrBrushPersonSeg",
            };
            m_SegThread.Start();
        }

        private void StopSegWorker()
        {
            m_SegThreadRun = false;
            // Wait for the current inference to finish (normally tens
            // of ms) so a restart never runs two threads on the same
            // interpreter buffers. If it somehow hangs, keep the
            // reference: StartSegWorker then refuses to spawn another.
            if (m_SegThread == null || m_SegThread.Join(1000))
                m_SegThread = null;
        }

        private void SegWorkerLoop()
        {
            int doneSeq = 0;
            byte[] y = null, u = null, v = null;
            while (m_SegThreadRun)
            {
                int seq, yStride, uStride, uPixel, vStride, vPixel, w, h;
                lock (m_FrameLock)
                {
                    seq = m_FrameSeq;
                    if (seq == doneSeq || m_FrameY == null)
                    {
                        y = null;
                    }
                    else
                    {
                        // Copy under the lock; the camera thread keeps
                        // writing its own buffers meanwhile.
                        y = (byte[])m_FrameY.Clone();
                        u = (byte[])m_FrameU.Clone();
                        v = (byte[])m_FrameV.Clone();
                    }
                    yStride = m_FrameYStride;
                    uStride = m_FrameUStride; uPixel = m_FrameUPixel;
                    vStride = m_FrameVStride; vPixel = m_FrameVPixel;
                    w = m_FrameWidth; h = m_FrameHeight;
                }
                if (y == null)
                {
                    Thread.Sleep(8);
                    continue;
                }
                doneSeq = seq;
                if (!m_Segmenter.Run(y, yStride, u, uStride, uPixel,
                        v, vStride, vPixel, w, h))
                {
                    // Inference broke: stop rather than spin; the panel
                    // status shows the failure and motion takes over.
                    break;
                }
            }
        }

        // PCA: HEADSET_CAMERA permission, then Camera2 frame capture.
        // Passthrough must be enabled on the headset for frames to flow
        // (Meta requirement, Horizon OS v74+, Quest 3/3S).
        // Panel PCA button: force a clean restart (the old probe was
        // a no-op when the camera claimed to be running but no
        // frames arrived).
        public void RestartPca()
        {
            m_WatchdogRestarts = 0;
            m_CamIdOverride = -1;
            m_BlackSince = -1f;
            m_CamState = "수동 재시작";
            StopPcaCamera();
            ProbePca(requestPermission: true);
        }

        public void ProbePca(bool requestPermission)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            const string kPerm = "horizonos.permission.HEADSET_CAMERA";
            if (!Permission.HasUserAuthorizedPermission(kPerm))
            {
                m_PermState = requestPermission ? "요청 중" : "없음";
                m_CamState = "권한 대기";
                PcaStatus = "PCA: 카메라 권한 없음\n권한 창이 뜨면 허용해 주세요";
                if (requestPermission)
                {
                    m_LastPermRequest = Time.time;
                    var cb = new PermissionCallbacks();
                    cb.PermissionGranted += _ =>
                    {
                        m_PermState = "허용됨";
                        PcaStatus = "PCA: 권한 허용됨\n카메라 여는 중...";
                        StartPcaCamera();
                        StateChanged?.Invoke();
                    };
                    cb.PermissionDenied += _ =>
                    {
                        m_PermState = "거부됨";
                        m_CamState = "권한 거부";
                        PcaStatus = "PCA: 권한 거부됨\n설정 > 앱 > XR Brush > 권한\n> 헤드셋 카메라 허용 후 다시 눌러 주세요";
                        StateChanged?.Invoke();
                    };
                    cb.PermissionDeniedAndDontAskAgain += _ =>
                    {
                        m_PermState = "거부 고정";
                        m_CamState = "권한 거부 고정";
                        PcaStatus = "PCA: 권한 거부 고정\n설정 > 앱 > XR Brush > 권한\n> 헤드셋 카메라 허용 후 다시 눌러 주세요";
                        StateChanged?.Invoke();
                    };
                    Permission.RequestUserPermission(kPerm, cb);
                }
                StateChanged?.Invoke();
                return;
            }
            m_PermState = "허용됨";
            StartPcaCamera();
#else
            PcaStatus = "PCA: 퀘스트 실기에서만 확인 가능";
#endif
            StateChanged?.Invoke();
        }

        public void StopPcaCamera()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try { m_CamSession?.Call("close"); } catch { }
            try { m_CamDevice?.Call("close"); } catch { }
            try { m_ImageReader?.Call("close"); } catch { }
            try { m_CamThread?.Call<bool>("quitSafely"); } catch { }
            m_CamSession = null; m_CamDevice = null;
            m_ImageReader = null; m_CamThread = null; m_CamHandler = null;
            m_CamStarting = false; m_CamRunning = false;
#endif
            m_LastFrameTicks = 0;
            m_CamStartTime = -1f;
            m_MotionCells.Clear();
            m_MotionBlobs.Clear(); m_BlobCells.Clear();
            m_BackgroundInit = false;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private void StartPcaCamera()
        {
            if (m_CamRunning || m_CamStarting) return;
            m_CamStarting = true;
            m_CamState = "여는 중";
            m_CamStartTime = Time.time;
            try
            {
                m_CamThread = new AndroidJavaObject("android.os.HandlerThread", "XrBrushPca");
                m_CamThread.Call("start");
                using (var looper = m_CamThread.Call<AndroidJavaObject>("getLooper"))
                    m_CamHandler = new AndroidJavaObject("android.os.Handler", looper);

                using (var readerClass = new AndroidJavaClass("android.media.ImageReader"))
                    // 640x480, YUV_420_888 (35), maxImages 3.
                    m_ImageReader = readerClass.CallStatic<AndroidJavaObject>(
                        "newInstance", 640, 480, 35, 3);
                m_ImageReader.Call("setOnImageAvailableListener",
                    new ImageListener(this), m_CamHandler);

                string chosenId;
                string allIds;
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var mgr = activity.Call<AndroidJavaObject>("getSystemService", "camera"))
                {
                    string[] ids = mgr.Call<string[]>("getCameraIdList");
                    allIds = string.Join(",", ids);
                    if (ids.Length == 0)
                        throw new Exception("카메라 목록이 비어 있음 (패스스루 켜짐/권한 확인)");
                    // Identify the passthrough RGB camera by Meta's
                    // vendor tags (camera_source=0, position 0=left)
                    // instead of guessing an id: the id list also
                    // contains non-passthrough cameras, and opening
                    // one of those yields black frames forever.
                    // Fallback: id 50 (Quest 3 left RGB), else first.
                    // The watchdog can force-cycle ids on black frames.
                    chosenId = null;
                    string tagInfo = "";
                    if (m_CamIdOverride >= 0)
                    {
                        chosenId = ids[m_CamIdOverride % ids.Length];
                        tagInfo = "cycle";
                    }
                    else
                    {
                        string sourceOnly = null;
                        foreach (string id in ids)
                        {
                            int source = ReadVendorTag(mgr, id,
                                "com.meta.extra_metadata.camera_source");
                            int position = ReadVendorTag(mgr, id,
                                "com.meta.extra_metadata.position");
                            tagInfo += $"{id}:s{source}p{position} ";
                            if (source == 0 && position == 0) chosenId = id;
                            else if (source == 0 && sourceOnly == null)
                                sourceOnly = id;
                        }
                        if (chosenId == null) chosenId = sourceOnly;
                        if (chosenId == null)
                            chosenId = Array.IndexOf(ids, "50") >= 0
                                ? "50" : ids[0];
                    }
                    m_CamIds = allIds + "->" + chosenId + " " + tagInfo.Trim();
                    PcaStatus = $"PCA: 카메라 [{allIds}] 중 {chosenId} 여는 중...";
                    // CameraDevice.StateCallback is an abstract class:
                    // AndroidJavaProxy cannot implement it. Go through
                    // the Java bridge (CameraBridge.java), which
                    // subclasses it and forwards to our interface.
                    using (var bridge = new AndroidJavaClass(
                               "com.hexter.xrbrush.CameraBridge"))
                    using (var callback = bridge.CallStatic<AndroidJavaObject>(
                               "deviceCallback", new CameraListener(this)))
                        mgr.Call("openCamera", chosenId, callback, m_CamHandler);
                }
            }
            catch (Exception e)
            {
                m_CamStarting = false;
                m_CamState = "열기 실패: " + e.Message;
                PcaStatus = "PCA: 카메라 열기 실패\n" + e.Message +
                    "\n패스스루가 켜져 있는지 확인해 주세요";
                StopPcaCamera();
            }
        }

        // Meta vendor tag from CameraCharacteristics by name.
        // Returns -999 when unreadable (older OS / not a Meta tag).
        private static int ReadVendorTag(AndroidJavaObject mgr,
            string cameraId, string tagName)
        {
            try
            {
                using (var chars = mgr.Call<AndroidJavaObject>(
                           "getCameraCharacteristics", cameraId))
                using (var intClass = new AndroidJavaClass("java.lang.Integer"))
                using (var key = new AndroidJavaObject(
                           "android.hardware.camera2.CameraCharacteristics$Key",
                           tagName, intClass))
                using (var value = chars.Call<AndroidJavaObject>("get", key))
                {
                    return value != null ? value.Call<int>("intValue") : -998;
                }
            }
            catch { return -999; }
        }

        // Implements CameraBridge.Listener (a real interface, so
        // AndroidJavaProxy works) -- see CameraBridge.java.
        private class CameraListener : AndroidJavaProxy
        {
            private readonly TouchParticleManager m_Mgr;
            public CameraListener(TouchParticleManager mgr)
                : base("com.hexter.xrbrush.CameraBridge$Listener") { m_Mgr = mgr; }

            public void onCameraOpened(AndroidJavaObject device)
            {
                try
                {
                    m_Mgr.m_CamDevice = device;
                    using (var surface = m_Mgr.m_ImageReader.Call<AndroidJavaObject>("getSurface"))
                    using (var list = new AndroidJavaObject("java.util.ArrayList"))
                    using (var bridge = new AndroidJavaClass(
                               "com.hexter.xrbrush.CameraBridge"))
                    using (var callback = bridge.CallStatic<AndroidJavaObject>(
                               "sessionCallback", new CameraListener(m_Mgr)))
                    {
                        list.Call<bool>("add", surface);
                        device.Call("createCaptureSession", list,
                            callback, m_Mgr.m_CamHandler);
                    }
                    m_Mgr.m_CamState = "열림·세션 만드는 중";
                    m_Mgr.m_PendingPcaStatus = "PCA: 카메라 열림\n촬영 세션 만드는 중...";
                }
                catch (Exception e)
                {
                    m_Mgr.m_CamState = "세션 생성 실패: " + e.Message;
                    m_Mgr.m_CamStarting = false;
                    m_Mgr.m_PendingPcaStatus = "PCA: 세션 생성 실패\n" + e.Message;
                }
            }

            public void onCameraDisconnected()
            {
                m_Mgr.m_CamState = "연결 끊김";
                m_Mgr.m_PendingPcaStatus = "PCA: 카메라 연결 끊김\n인물앞 버튼을 다시 눌러 주세요";
                m_Mgr.m_CamRunning = false; m_Mgr.m_CamStarting = false;
            }

            public void onCameraError(int error)
            {
                m_Mgr.m_CamState = $"오류 {error}";
                m_Mgr.m_PendingPcaStatus = $"PCA: 카메라 오류 {error}\n패스스루 켜짐/권한 확인 후 다시 눌러 주세요";
                m_Mgr.m_CamRunning = false; m_Mgr.m_CamStarting = false;
            }

            public void onSessionConfigured(AndroidJavaObject session)
            {
                try
                {
                    m_Mgr.m_CamSession = session;
                    using (var surface = m_Mgr.m_ImageReader.Call<AndroidJavaObject>("getSurface"))
                    using (var builder = m_Mgr.m_CamDevice.Call<AndroidJavaObject>(
                               "createCaptureRequest", 1)) // TEMPLATE_PREVIEW
                    {
                        builder.Call("addTarget", surface);
                        using (var request = builder.Call<AndroidJavaObject>("build"))
                            session.Call<int>("setRepeatingRequest", request,
                                (AndroidJavaObject)null, m_Mgr.m_CamHandler);
                    }
                    m_Mgr.m_CamRunning = true;
                    m_Mgr.m_CamStarting = false;
                    m_Mgr.m_CamState = "촬영 중·프레임 대기";
                    m_Mgr.m_PendingPcaStatus = "PCA: 프레임 받는 중\n앞에서 움직여 보세요";
                }
                catch (Exception e)
                {
                    m_Mgr.m_CamState = "촬영 시작 실패: " + e.Message;
                    m_Mgr.m_PendingPcaStatus = "PCA: 촬영 시작 실패\n" + e.Message;
                    m_Mgr.m_CamStarting = false;
                }
            }

            public void onSessionConfigureFailed()
            {
                m_Mgr.m_CamState = "세션 설정 실패";
                m_Mgr.m_PendingPcaStatus = "PCA: 세션 설정 실패\n인물앞 버튼을 다시 눌러 주세요";
                m_Mgr.m_CamStarting = false;
            }
        }

        private class ImageListener : AndroidJavaProxy
        {
            private readonly TouchParticleManager m_Mgr;
            public ImageListener(TouchParticleManager mgr)
                : base("android.media.ImageReader$OnImageAvailableListener") { m_Mgr = mgr; }

            public void onImageAvailable(AndroidJavaObject reader)
            {
                AndroidJavaObject image = null;
                try
                {
                    image = reader.Call<AndroidJavaObject>("acquireLatestImage");
                    if (image == null)
                    {
                        Interlocked.Increment(ref m_Mgr.m_ImgNullCount);
                        return;
                    }
                    m_Mgr.ReadYPlane(image);
                }
                catch (Exception e)
                {
                    // Never swallow silently: a per-frame exception
                    // here looks exactly like "person not detected".
                    Interlocked.Increment(ref m_Mgr.m_ImgErrorCount);
                    m_Mgr.m_ImgLastError = e.GetType().Name + ": " + e.Message;
                }
                finally
                {
                    try { image?.Call("close"); } catch { }
                    image?.Dispose();
                }
            }
        }

        // Camera thread: copy Y plane into the motion grid and, when ML
        // detection is on, the full YUV frame for the segmenter. Plane
        // buffers are direct, so read them via native addresses
        // (passing a managed byte[] to Java would copy in and never
        // come back).
        private void ReadYPlane(AndroidJavaObject image)
        {
            int width = image.Call<int>("getWidth");
            int height = image.Call<int>("getHeight");
            if (width <= 0 || height <= 0) return;
            using (var planes = image.Call<AndroidJavaObject>("getPlanes"))
            using (var arrayClass = new AndroidJavaClass("java.lang.reflect.Array"))
            {
                // Buffers are reused frame to frame (double-buffered
                // against the segmenter worker) to avoid GC churn.
                CopyPlane(arrayClass, planes, 0, height, m_CamYReuse,
                    out byte[] yPlane, out int yStride, out int yPixel);
                m_CamYReuse = yPlane;
                if (yPlane == null) return;
                var row = new byte[width * Math.Max(1, yPixel)];
                lock (m_GridLock)
                {
                    for (int gy = 0; gy < GridH; gy++)
                    {
                        int srcY = gy * height / GridH;
                        Array.Copy(yPlane, srcY * yStride, row, 0,
                            Math.Min(row.Length, yPlane.Length - srcY * yStride));
                        for (int gx = 0; gx < GridW; gx++)
                        {
                            int srcX = gx * width / GridW;
                            m_Grid[gy * GridW + gx] = row[srcX * yPixel];
                        }
                    }
                }
                // Sampled mean luma for the black-frame diagnosis.
                {
                    long sum = 0; int n = 0;
                    for (int y = 0; y < height; y += 16)
                    {
                        int rowOff = y * yStride;
                        for (int x = 0; x < width; x += 16)
                        {
                            int idx = rowOff + x * yPixel;
                            if (idx < yPlane.Length) { sum += yPlane[idx]; n++; }
                        }
                    }
                    if (n > 0) m_LumaMean = sum / (float)n;
                }
                if (UseMlDetect && Target != TouchFxTarget.Hands)
                {
                    int chromaH = (height + 1) / 2;
                    CopyPlane(arrayClass, planes, 1, chromaH, m_CamUReuse,
                        out byte[] uPlane, out int uStride, out int uPixel);
                    CopyPlane(arrayClass, planes, 2, chromaH, m_CamVReuse,
                        out byte[] vPlane, out int vStride, out int vPixel);
                    m_CamUReuse = uPlane; m_CamVReuse = vPlane;
                    if (uPlane != null && vPlane != null)
                    {
                        lock (m_FrameLock)
                        {
                            // Publish filled buffers, take the previous
                            // published ones back as next frame's reuse.
                            m_CamYReuse = m_FrameY; m_FrameY = yPlane;
                            m_FrameYStride = yStride;
                            m_CamUReuse = m_FrameU; m_FrameU = uPlane;
                            m_FrameUStride = uStride; m_FrameUPixel = uPixel;
                            m_CamVReuse = m_FrameV; m_FrameV = vPlane;
                            m_FrameVStride = vStride; m_FrameVPixel = vPixel;
                            m_FrameWidth = width; m_FrameHeight = height;
                            m_FrameSeq++;
                        }
                    }
                }
            }
            Interlocked.Increment(ref m_FrameCount);
            m_LastFrameTicks = DateTime.UtcNow.Ticks;
            m_CamState = $"프레임 수신 {width}x{height}";
        }

        // Copy one image plane (stride * rows bytes) out of its direct
        // buffer, reusing the given array when the size matches. rows
        // is height for Y, ceil(height/2) for chroma.
        private static void CopyPlane(AndroidJavaClass arrayClass,
            AndroidJavaObject planes, int index, int rows, byte[] reuse,
            out byte[] data, out int rowStride, out int pixelStride)
        {
            data = null; rowStride = 0; pixelStride = 1;
            using (var plane = arrayClass.CallStatic<AndroidJavaObject>(
                       "get", planes, index))
            using (var buffer = plane.Call<AndroidJavaObject>("getBuffer"))
            {
                rowStride = plane.Call<int>("getRowStride");
                pixelStride = Math.Max(1, plane.Call<int>("getPixelStride"));
                IntPtr addr;
                unsafe
                {
                    addr = (IntPtr)AndroidJNI.GetDirectBufferAddress(
                        buffer.GetRawObject());
                }
                if (addr == IntPtr.Zero || rowStride <= 0) return;
                int capacity = buffer.Call<int>("capacity");
                int bytes = Math.Min(capacity, rowStride * rows);
                if (bytes <= 0) return;
                data = reuse != null && reuse.Length == rowStride * rows
                    ? reuse : new byte[rowStride * rows];
                Marshal.Copy(addr, data, 0, bytes);
            }
        }
#endif

        // Main thread, ~15 Hz: person mask -> blobs. ML segmentation
        // is primary; motion differencing is the fallback when ML is
        // toggled off, failed to init, or produced no mask at all
        // within a few seconds of frames flowing.
        private void ProcessPerson()
        {
            if (!PcaFramesFlowing) { m_MotionCells.Clear(); m_MotionBlobs.Clear(); m_BlobCells.Clear(); return; }
            if (Time.time - m_LastMotionProcess < 0.066f) return;
            m_LastMotionProcess = Time.time;
            if (UseMlDetect && m_Segmenter.MaskFresh &&
                m_Segmenter.CopyMask(m_MaskCopy))
            {
                // A fresh-but-empty mask must not block the motion
                // fallback forever: if ML sees nobody for 2 s while
                // frames flow, run motion too and use its blobs.
                // Same for a mask covering nearly the whole frame
                // (wrong threshold / wrong camera): its boundary is
                // the frame edge, never the person.
                if (m_Segmenter.MaskCoverage < 0.003f ||
                    m_Segmenter.MaskCoverage > 0.85f)
                {
                    if (m_MlEmptySince < 0f) m_MlEmptySince = Time.time;
                    if (Time.time - m_MlEmptySince > 2f)
                    {
                        MlEmptyFallback = true;
                        ProcessMotionMask();
                        return;
                    }
                }
                else
                {
                    m_MlEmptySince = -1f;
                    MlEmptyFallback = false;
                }
                ProcessMlMask();
                return;
            }
            MlEmptyFallback = false;
            bool mlExpected = UseMlDetect && m_Segmenter.Ready &&
                m_PersonCamStartTime > 0f &&
                Time.time - m_PersonCamStartTime < 3f;
            if (mlExpected)
            {
                // Give the first inference a moment instead of flashing
                // motion blobs that then vanish.
                m_MotionCells.Clear();
                m_MotionBlobs.Clear(); m_BlobCells.Clear();
                return;
            }
            ProcessMotionMask();
        }

        // ML mask (257x257, row 0 = top, same orientation as the PCA
        // frame) downsampled onto the outline grid, then blobbed.
        // Several people share the mask; separated people form
        // separate blobs, overlapping people merge into one.
        private void ProcessMlMask()
        {
            var mask = new bool[GridW * GridH];
            const int S = PersonSegmenter.InputSize;
            for (int gy = 0; gy < GridH; gy++)
            {
                int my = gy * S / GridH;
                for (int gx = 0; gx < GridW; gx++)
                {
                    int mx = gx * S / GridW;
                    mask[gy * GridW + gx] = m_MaskCopy[my * S + mx] > 0.5f; // probability
                }
            }
            // A person blob on this grid is at least a few dozen cells;
            // smaller specks are mask noise.
            ExtractBlobs(mask, minCells: 24);
        }

        // Fallback: background model + frame-difference motion cells.
        private void ProcessMotionMask()
        {
            byte[] snapshot;
            lock (m_GridLock) snapshot = (byte[])m_Grid.Clone();
            if (!m_BackgroundInit)
            {
                for (int i = 0; i < snapshot.Length; i++) m_Background[i] = snapshot[i];
                m_BackgroundInit = true;
                m_MotionCells.Clear();
                m_MotionBlobs.Clear(); m_BlobCells.Clear();
                return;
            }
            int motion = 0;
            for (int i = 0; i < snapshot.Length; i++)
            {
                float diff = Mathf.Abs(snapshot[i] - m_Background[i]);
                if (diff > 18f) motion++;
            }
            // Whole frame changing = headset moving, not people.
            bool cameraMoving = motion > snapshot.Length * 0.6f;
            var mask = new bool[snapshot.Length];
            for (int i = 0; i < snapshot.Length; i++)
            {
                float diff = Mathf.Abs(snapshot[i] - m_Background[i]);
                mask[i] = !cameraMoving && diff > 18f;
                float alpha = cameraMoving ? 0.2f : (diff > 18f ? 0.002f : 0.03f);
                m_Background[i] += (snapshot[i] - m_Background[i]) * alpha;
            }
            ExtractBlobs(mask, minCells: 3);
        }

        // Connected components (4-neighbour BFS) over the person mask:
        // one blob per separated person, largest first, capped at 8.
        // Boundary cells drive the outline style; all cells drive the
        // point-cloud avatar style.
        private void ExtractBlobs(bool[] mask, int minCells)
        {
            m_MotionCells.Clear();
            var blobs = new List<(List<Vector2> boundary, List<Vector2> all)>();
            var visited = new bool[mask.Length];
            var queue = new Queue<int>();
            for (int start = 0; start < mask.Length; start++)
            {
                if (!mask[start] || visited[start]) continue;
                var boundaryCells = new List<Vector2>();
                var allCells = new List<Vector2>();
                queue.Clear();
                queue.Enqueue(start);
                visited[start] = true;
                while (queue.Count > 0)
                {
                    int i = queue.Dequeue();
                    int gx = i % GridW, gy = i / GridW;
                    var cell = new Vector2(
                        gx / (float)(GridW - 1) * 2f - 1f,
                        gy / (float)(GridH - 1) * 2f - 1f);
                    allCells.Add(cell);
                    // Boundary only: a cell touching non-person is on
                    // the outline. Interior cells never emit in outline
                    // style, so particles hug the silhouette edge.
                    bool boundary =
                        gx == 0 || !mask[i - 1] || gx == GridW - 1 || !mask[i + 1] ||
                        gy == 0 || !mask[i - GridW] || gy == GridH - 1 || !mask[i + GridW];
                    if (boundary) boundaryCells.Add(cell);
                    if (gx > 0 && mask[i - 1] && !visited[i - 1]) { visited[i - 1] = true; queue.Enqueue(i - 1); }
                    if (gx < GridW - 1 && mask[i + 1] && !visited[i + 1]) { visited[i + 1] = true; queue.Enqueue(i + 1); }
                    if (gy > 0 && mask[i - GridW] && !visited[i - GridW]) { visited[i - GridW] = true; queue.Enqueue(i - GridW); }
                    if (gy < GridH - 1 && mask[i + GridW] && !visited[i + GridW]) { visited[i + GridW] = true; queue.Enqueue(i + GridW); }
                }
                if (allCells.Count >= minCells && boundaryCells.Count >= 3)
                    blobs.Add((boundaryCells, allCells));
            }
            blobs.Sort((a, b) => b.all.Count.CompareTo(a.all.Count));
            m_MotionBlobs.Clear(); m_BlobCells.Clear();
            for (int i = 0; i < blobs.Count && i < 8; i++)
            {
                m_MotionBlobs.Add(blobs[i].boundary);
                m_BlobCells.Add(blobs[i].all);
                m_MotionCells.AddRange(blobs[i].all);
            }
        }

        private float m_NextHandSearch;
        private void EnsureHandSubsystem()
        {
            if (m_Hands != null && m_Hands.running) return;
            if (Time.unscaledTime < m_NextHandSearch) return;
            m_NextHandSearch = Time.unscaledTime + 0.5f;
            m_HandList.Clear();
            SubsystemManager.GetSubsystems(m_HandList);
            foreach (var sub in m_HandList)
            {
                if (sub == null) continue;
                // Auto-start can be off / subsystem created but not started:
                // joint code then compiles and runs yet nothing is tracked.
                if (!sub.running) { try { sub.Start(); } catch { } }
                if (sub.running) { m_Hands = sub; return; }
            }
            m_Hands = null;
        }

        // Joint/device poses are in tracking space; controller attach
        // points are world. Convert through the camera rig (tracking
        // origin) so hand particles land on the actual hand.
        private Vector3 TrackingToWorld(Vector3 local)
        {
            Transform origin = AndroidXRHandBridge.Instance != null
                ? AndroidXRHandBridge.Instance.trackingOrigin : null;
            if (origin == null)
            {
                Camera cam = App.VrSdk != null ? App.VrSdk.GetVrCamera() : Camera.main;
                if (cam != null) origin = cam.transform.parent;
            }
            return origin != null ? origin.TransformPoint(local) : local;
        }

        private bool TryHandPos(bool left, out Vector3 pos)
        {
            pos = Vector3.zero;
            EnsureHandSubsystem();
            if (m_Hands != null && m_Hands.running)
            {
                XRHand hand = left ? m_Hands.leftHand : m_Hands.rightHand;
                if (hand.isTracked)
                {
                    foreach (var jointId in new[]{ XRHandJointID.Palm, XRHandJointID.Wrist,
                                                    XRHandJointID.IndexProximal })
                    {
                        if (hand.GetJoint(jointId).TryGetPose(out Pose pose))
                        {
                            pos = TrackingToWorld(pose.position);
                            return true;
                        }
                    }
                }
            }
            // Fallback: Meta hand-tracking aim device at the hand node.
            // Independent of XRHandSubsystem, works controller-free.
            var devices = new List<InputDevice>();
            InputDevices.GetDevicesAtXRNode(
                left ? XRNode.LeftHand : XRNode.RightHand, devices);
            foreach (var d in devices)
            {
                if (!d.isValid || d.name == null ||
                    d.name.IndexOf("Hand", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (d.TryGetFeatureValue(CommonUsages.isTracked, out bool tracked) &&
                    tracked &&
                    d.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 p))
                {
                    pos = TrackingToWorld(p);
                    return true;
                }
            }
            // Bridge visual pose (hand-routed sides only).
            if (AndroidXRHandBridge.TryGetHandVisualPose(!left, out Pose vp))
            {
                pos = vp.position;
                return true;
            }
            return false;
        }

        private bool ControllerTracked(bool left)
        {
            var d = InputDevices.GetDeviceAtXRNode(
                left ? XRNode.LeftHand : XRNode.RightHand);
            return d.isValid &&
                d.TryGetFeatureValue(CommonUsages.isTracked, out bool t) && t &&
                (d.name == null ||
                 d.name.IndexOf("Hand", StringComparison.OrdinalIgnoreCase) < 0);
        }

        private void Update()
        {
            // Camera callbacks run on a handler thread; they only set
            // m_PendingPcaStatus, applied here on the main thread.
            string pending = m_PendingPcaStatus;
            if (pending != null)
            {
                m_PendingPcaStatus = null;
                PcaStatus = pending;
                StateChanged?.Invoke();
            }
            // Camera watchdog: person target selected but no frame
            // for 5 s (never opened, stuck starting, or stream died)
            // -> restart instead of sitting dead until reinstall.
            // A stuck m_CamRunning previously made re-pressing the
            // person button a no-op.
            if (IsOn && Target != TouchFxTarget.Hands &&
                !PcaFramesFlowing &&
                Time.time - m_LastWatchdogRestart > 5f &&
                (m_CamStartTime < 0f || Time.time - m_CamStartTime > 5f))
            {
                m_LastWatchdogRestart = Time.time;
                m_WatchdogRestarts++;
                m_CamState = $"프레임 없음·재시작 {m_WatchdogRestarts}회";
                StopPcaCamera();
                // Re-ask for permission at most every 30 s: the old
                // watchdog never re-asked, so one missed/denied
                // dialog left person mode dead until reinstall.
                ProbePca(requestPermission:
                    Time.time - m_LastPermRequest > 30f);
            }
            // Black-frame watchdog: frames flow but stay near-black
            // (passthrough off, or a non-passthrough camera opened).
            // Cycle to the next camera id and restart.
            if (IsOn && Target != TouchFxTarget.Hands &&
                PcaFramesFlowing && m_LumaMean >= 0f && m_LumaMean < 3f)
            {
                if (m_BlackSince < 0f) m_BlackSince = Time.time;
                else if (Time.time - m_BlackSince > 4f &&
                         Time.time - m_LastWatchdogRestart > 5f)
                {
                    m_BlackSince = -1f;
                    m_LastWatchdogRestart = Time.time;
                    m_WatchdogRestarts++;
                    m_CamIdOverride = m_CamIdOverride < 0
                        ? 0 : m_CamIdOverride + 1;
                    m_CamState = $"검은 프레임·카메라 교체 {m_CamIdOverride}";
                    StopPcaCamera();
                    ProbePca(requestPermission: false);
                }
            }
            else m_BlackSince = -1f;
            UpdateHud();
            UpdatePaletteToggle();
            if (!IsOn || m_Ps == null) return;
            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt <= 0f) return;

            ProcessPerson();
            CheckGestures();
            EmitGestureMotion(dt);
            float audio = Mathf.Clamp01(AudioCaptureManager.CurrentLevel01);
            var def = Def(Preset);

            m_EmitterCenters.Clear();
            // (pos, speed, ring, accumIndex, rateMul, sizeMul)
            var emitters = new List<(Vector3, float, float, int, float, float)>();
            if (Target != TouchFxTarget.Person)
            {
                for (int side = 0; side < 2; side++)
                {
                    Vector3 pos;
                    // Hand first and independent of controller state.
                    // Controller fallback only when that controller is
                    // actually tracked -- a put-down controller's stale
                    // attach point must not emit or mask the hand.
                    bool ok = TryHandPos(side == 0, out pos);
                    m_HandSource[side] = ok ? "HAND" : "NO";
                    if (!ok && ControllerTracked(side == 0) &&
                        InputManager.m_Instance != null)
                    {
                        Transform t = side == 0
                            ? InputManager.m_Instance.GetWandControllerAttachPoint()
                            : InputManager.m_Instance.GetBrushControllerAttachPoint();
                        if (t != null) { pos = t.position; ok = true; m_HandSource[side] = "CTRL"; }
                    }
                    if (!ok) { m_PrevValid[side] = false; continue; }
                    float speed = m_PrevValid[side]
                        ? Vector3.Distance(pos, m_PrevPos[side]) / dt : 0f;
                    m_PrevPos[side] = pos; m_PrevValid[side] = true;
                    emitters.Add((pos, speed, 0.03f, side, 1f, 1f));
                    m_EmitterCenters.Add(pos);
                }
            }
            if (Target != TouchFxTarget.Hands)
            {
                Camera cam = App.VrSdk != null ? App.VrSdk.GetVrCamera() : Camera.main;
                if (cam != null)
                {
                    bool motionActive = PcaFramesFlowing && m_MotionBlobs.Count > 0; // person blobs (ML or motion)
                    if (motionActive)
                    {
                        if (!m_PersonAnchorValid)
                        {
                            // Anchor the outline plane in WORLD space at
                            // the person, using the head pose right now.
                            // After this it does not move with the headset.
                            Vector3 fwd = cam.transform.forward; fwd.y = 0f;
                            if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
                            fwd.Normalize();
                            m_PersonPlanePoint = cam.transform.position + fwd * 1.8f;
                            m_PersonPlanePoint.y = Mathf.Max(
                                0.4f, cam.transform.position.y - 0.3f);
                            m_PersonPlaneNormal = -fwd;
                            m_PersonAnchorFwd = fwd;
                            m_PersonAnchorValid = true;
                            Burst(m_PersonPlanePoint, 40, 0.5f);
                        }
                        // Head-pose compensation + reacquisition: the
                        // plane is world-fixed and rays come from the
                        // current camera, so turning the head keeps
                        // particles on the person. If the head turns
                        // far away (>60 deg) the person is out of view:
                        // suspend emission but KEEP the anchor, so
                        // looking back reacquires the same spot instead
                        // of dragging particles along with the headset.
                        Vector3 camFwd = cam.transform.forward; camFwd.y = 0f;
                        float yawOff = camFwd.sqrMagnitude > 0.01f
                            ? Vector3.Angle(camFwd.normalized, m_PersonAnchorFwd)
                            : 0f;
                        if (yawOff <= 60f)
                        {
                            m_LastMotionTime = Time.time;
                            EmitMotionSilhouette(cam, def, audio, dt);
                        }
                    }
                    else if (Time.time - m_LastMotionTime > 10f)
                    {
                        // Person gone/still for a while: next motion
                        // re-anchors at wherever they are then.
                        m_PersonAnchorValid = false;
                    }
                    m_WasMotionActive = motionActive;
                }
            }

            foreach (var e in emitters)
            {
                float follow = Mathf.Clamp01(e.Item2 / 1.2f);
                float drive;
                switch (Mode)
                {
                    case TouchFxMode.Audio: drive = 0.15f + audio * 1.6f; break;
                    case TouchFxMode.Follow: drive = 0.25f + follow * 1.8f; break;
                    default: drive = 0.2f + audio * 1.2f + follow * 1.2f; break;
                }
                m_EmitAccum[e.Item4] += def.Rate * e.Item5 * RateScale * drive * dt;
                int count = Mathf.FloorToInt(m_EmitAccum[e.Item4]);
                if (count <= 0) continue;
                m_EmitAccum[e.Item4] -= count;
                count = Mathf.Min(count, 400);
                float sizeBoost = (Mode == TouchFxMode.Follow ? 1f : 1f + audio * 1.5f) * e.Item6;
                for (int i = 0; i < count; i++)
                {
                    Vector3 offset = UnityEngine.Random.insideUnitSphere * e.Item3;
                    if (e.Item3 > 0.1f) offset.y *= 1.7f;
                    EmitOne(e.Item1 + offset, def, sizeBoost, follow);
                }
            }
            // Beat burst: sharp audio level jump (read-only level).
            if (Mode != TouchFxMode.Follow && audio > 0.55f && audio - m_PrevAudio > 0.3f)
                foreach (var c in m_EmitterCenters) Burst(c, 90, 0.9f);
            m_PrevAudio = audio;
            ApplyOperators(dt);
        }

        // Head-locked diagnosis strip at the bottom of the view,
        // person modes only. The palette status sits behind the
        // left hand; this is readable while looking at the person.
        private void UpdateHud()
        {
            bool show = IsOn && Target != TouchFxTarget.Hands;
            Camera cam = App.VrSdk != null
                ? App.VrSdk.GetVrCamera() : Camera.main;
            if (!show || cam == null)
            {
                if (m_Hud != null && m_Hud.activeSelf) m_Hud.SetActive(false);
                return;
            }
            if (m_Hud == null)
            {
                m_Hud = new GameObject("TouchFxDiagHud");
                var quad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                quad.name = "HudBackground";
                Destroy(quad.GetComponent<Collider>());
                quad.transform.SetParent(m_Hud.transform, false);
                quad.transform.localPosition = new Vector3(0f, 0f, 0.012f);
                quad.transform.localScale = new Vector3(1.12f, 0.30f, 1f);
                Shader sh = Shader.Find("Sprites/Default") ??
                    Shader.Find("Unlit/Color");
                var mat = new Material(sh)
                {
                    color = new Color(0f, 0f, 0.05f, 0.82f),
                };
                quad.GetComponent<MeshRenderer>().material = mat;
                var textGo = new GameObject("HudText");
                textGo.transform.SetParent(m_Hud.transform, false);
                m_HudText = textGo.AddComponent<TextMeshPro>();
                m_HudText.fontSize = 0.040f;
                m_HudText.alignment = TextAlignmentOptions.Center;
                m_HudText.verticalAlignment = VerticalAlignmentOptions.Middle;
                m_HudText.color = Color.white;
                m_HudText.textWrappingMode = TextWrappingModes.Normal;
                var rect = m_HudText.rectTransform;
                rect.sizeDelta = new Vector2(1.08f, 0.28f);
            }
            if (m_Hud.transform.parent != cam.transform)
                m_Hud.transform.SetParent(cam.transform, false);
            m_Hud.transform.localPosition = new Vector3(0f, -0.55f, 1.25f);
            m_Hud.transform.localRotation = Quaternion.identity;
            m_Hud.transform.localScale = Vector3.one;
            if (!m_Hud.activeSelf) m_Hud.SetActive(true);
            if (Time.time >= m_NextHudUpdate)
            {
                m_NextHudUpdate = Time.time + 0.5f;
                m_HudText.text = DiagStatus;
            }
        }

        private void EmitOne(Vector3 pos, PresetDef def, float sizeBoost, float follow, float alphaScale = 1f, Vector3 outward = default)
        {
            var ep = new ParticleSystem.EmitParams
            {
                position = pos,
                velocity = UnityEngine.Random.insideUnitSphere * def.Speed
                    + outward
                    + Vector3.up * def.Rise
                    + (Mode != TouchFxMode.Audio
                        ? Vector3.up * follow * 0.2f : Vector3.zero),
                startLifetime = def.Life * UnityEngine.Random.Range(0.6f, 1.3f),
                startSize = def.Size * SizeScale * sizeBoost
                    * UnityEngine.Random.Range(0.7f, 1.4f),
                startColor = ScaledAlpha(
                    def.Colors[UnityEngine.Random.Range(0, def.Colors.Length)], alphaScale),
            };
            m_Ps.Emit(ep, 1);
        }

        private static Color ScaledAlpha(Color c, float a)
        { c.a *= a; return c; }

        // Motion boundary cells -> world points: cast a ray from the
        // current camera through each outline cell and intersect the
        // world-fixed person plane. Head turns move the rays, not the
        // plane, so particles stay on the person. Fixed 1.8 m plane
        // distance and approximate FOV are the known limits.
        private void EmitMotionSilhouette(Camera cam, PresetDef def,
            float audio, float dt)
        {
            bool avatar = PersonStyle == TouchFxPersonStyle.Avatar;
            float drive = Mode == TouchFxMode.Follow
                ? 1.2f : 0.7f + audio * 1.6f;
            m_EmitAccum[3] += def.Rate * (avatar ? 4.5f : 1.6f) * RateScale * drive * dt;
            int count = Mathf.Min(Mathf.FloorToInt(m_EmitAccum[3]), avatar ? 320 : 160);
            if (count <= 0) return;
            m_EmitAccum[3] -= count;
            float sizeBoost = (Mode == TouchFxMode.Follow ? 1f : 1f + audio * 1.2f) * (avatar ? 0.45f : 0.9f);
            Vector3 origin = cam.transform.position;
            for (int i = 0; i < count; i++)
            {
                // Equal share per blob so one big/close person does not
                // starve the others.
                int blobIdx = UnityEngine.Random.Range(0, m_MotionBlobs.Count);
                var blob = m_MotionBlobs[blobIdx];
                Vector2 cell = avatar && blobIdx < m_BlobCells.Count
                    ? m_BlobCells[blobIdx][UnityEngine.Random.Range(0, m_BlobCells[blobIdx].Count)]
                    : blob[UnityEngine.Random.Range(0, blob.Count)];
                Vector2 centroid = Vector2.zero;
                foreach (var c in blob) centroid += c;
                centroid /= Mathf.Max(1, blob.Count);
                // Cell (-1..1) -> camera ray. Image y grows downward,
                // hence -cell.y. tan(FOV/2) approx for the PCA camera.
                Vector3 dirLocal = new Vector3(cell.x * 0.47f, -cell.y * 0.36f, 1f);
                Vector3 dir = cam.transform.TransformDirection(dirLocal).normalized;
                float denom = Vector3.Dot(dir, m_PersonPlaneNormal);
                if (Mathf.Abs(denom) < 0.05f) continue;
                float t = Vector3.Dot(m_PersonPlanePoint - origin,
                    m_PersonPlaneNormal) / denom;
                if (t < 0.4f || t > 4f) continue;
                Vector3 pos = origin + dir * t
                    + UnityEngine.Random.insideUnitSphere * 0.015f;
                // Spread outward from the silhouette edge, away from the
                // blob centre, so particles bloom around the person
                // instead of covering them.
                Vector2 outCell = cell - centroid;
                Vector3 outward = (cam.transform.right * outCell.x
                    - cam.transform.up * outCell.y);
                outward = outward.sqrMagnitude > 0.0001f
                    ? outward.normalized * UnityEngine.Random.Range(0.15f, 0.45f)
                    : Vector3.zero;
                if (avatar)
                {
                    // Pseudo-depth jitter only: PCA has no per-pixel depth
                    // here, so the avatar is a flat point sheet with slight
                    // thickness, not a true 3D body scan.
                    pos += m_PersonPlaneNormal *
                        (Mathf.Sin(cell.x * 37f + cell.y * 53f) * 0.05f);
                    EmitOne(pos, def, sizeBoost, 0.5f, 0.9f, Vector3.zero);
                }
                else
                {
                    EmitOne(pos, def, sizeBoost, 0.5f, 0.55f, outward);
                }
            }
        }

    }
}
