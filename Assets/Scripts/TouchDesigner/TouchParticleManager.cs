// TouchDesigner-style particle prototype (stage 1).
// Opt-in, default OFF. Emitters follow the wearer's hands (XRHandSubsystem
// palm joints) or controllers, and/or a "person front" anchor placed ahead
// of the headset. Person segmentation needs Passthrough Camera API frames;
// this build only probes PCA permission/camera enumeration (see ProbePca)
// and does NOT recognize a person yet -- the front anchor is a placeholder
// ring where a person standing in front would be surrounded by particles.
// Audio path is read-only: level comes from AudioCaptureManager.CurrentLevel01
// (verified stage4-audio-fix2 path), nothing here touches capture.
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Hands;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

namespace TiltBrush
{
    public enum TouchFxMode { Audio = 0, Follow = 1, Both = 2 }
    public enum TouchFxTarget { Hands = 0, Person = 1, All = 2 }
    public enum TouchFxPreset { Firefly = 0, Flame = 1, Smoke = 2, Confetti = 3, Starlight = 4, Droplet = 5 }

    public class TouchParticleManager : MonoBehaviour
    {
        public static readonly string[] PresetLabels =
            { "Firefly 반딧불이", "Flame 불꽃", "Smoke 연기", "Confetti 컨페티", "Starlight 별빛", "Droplet 물방울" };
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
        public float RateScale { get; private set; } = 1f;
        public float SizeScale { get; private set; } = 1f;
        public string Status { get; private set; } =
            "꺼짐. 켜면 손/컨트롤러에서 파티클이 나와요. 인물 인식은 PCA 확인 단계예요.";
        public string PcaStatus { get; private set; } = "PCA 미확인";

        private ParticleSystem m_Ps;
        private float m_EmitAccum;
        private readonly Vector3[] m_PrevPos = new Vector3[4];
        private readonly bool[] m_PrevValid = new bool[4];
        private XRHandSubsystem m_Hands;
        private readonly List<XRHandSubsystem> m_HandList = new List<XRHandSubsystem>();

        private struct PresetDef
        {
            public Color[] Colors; public float Size, Life, Speed, Rise, Spread, Rate;
        }

        private static PresetDef Def(TouchFxPreset p)
        {
            switch (p)
            {
                case TouchFxPreset.Flame: return new PresetDef {
                    Colors = new[]{ new Color(1f,.45f,.1f), new Color(1f,.8f,.2f), new Color(.9f,.2f,.05f) },
                    Size=.05f, Life=.9f, Speed=.25f, Rise=.9f, Spread=.08f, Rate=140f };
                case TouchFxPreset.Smoke: return new PresetDef {
                    Colors = new[]{ new Color(.75f,.75f,.8f,.55f), new Color(.5f,.5f,.55f,.45f) },
                    Size=.16f, Life=2.6f, Speed=.08f, Rise=.35f, Spread=.14f, Rate=45f };
                case TouchFxPreset.Confetti: return new PresetDef {
                    Colors = new[]{ Color.red, Color.yellow, Color.cyan, Color.magenta, Color.green },
                    Size=.035f, Life=1.8f, Speed=.7f, Rise=-.55f, Spread=.3f, Rate=110f };
                case TouchFxPreset.Starlight: return new PresetDef {
                    Colors = new[]{ new Color(1f,1f,.85f), new Color(.7f,.85f,1f), Color.white },
                    Size=.025f, Life=1.4f, Speed=.12f, Rise=.05f, Spread=.22f, Rate=90f };
                case TouchFxPreset.Droplet: return new PresetDef {
                    Colors = new[]{ new Color(.3f,.65f,1f), new Color(.6f,.85f,1f) },
                    Size=.03f, Life=1.2f, Speed=.35f, Rise=-.9f, Spread=.16f, Rate=120f };
                default: return new PresetDef {
                    Colors = new[]{ new Color(.75f,1f,.45f), new Color(1f,.95f,.55f) },
                    Size=.032f, Life=2.2f, Speed=.16f, Rise=.12f, Spread=.2f, Rate=70f };
            }
        }

        private void Awake()
        {
            if (s_Instance != null && s_Instance != this) { Destroy(gameObject); return; }
            s_Instance = this;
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
            main.maxParticles = 8000;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = 2f;
            main.startSpeed = 0f;
            main.startSize = 0.04f;
            var emission = m_Ps.emission;
            emission.enabled = false; // manual Emit only
            var shape = m_Ps.shape;
            shape.enabled = false;
            var renderer = go.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.Billboard;
            Shader shader = Shader.Find("Particles/Standard Unlit")
                ?? Shader.Find("Legacy Shaders/Particles/Additive")
                ?? Shader.Find("Sprites/Default");
            if (shader != null)
            {
                var mat = new Material(shader);
                if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
                renderer.material = mat;
            }
            m_Ps.Play();
        }

        public void SetOn(bool on)
        {
            IsOn = on;
            if (!on && m_Ps != null) m_Ps.Clear();
            Status = on
                ? "켜짐. 패스스루 환경에서 손을 움직여 보세요. 소리 모드는 오디오 반응도 켜야 해요."
                : "꺼짐.";
            StateChanged?.Invoke();
        }

        public void SetMode(TouchFxMode m) { Mode = m; StateChanged?.Invoke(); }
        public void SetTarget(TouchFxTarget t)
        {
            Target = t;
            if (t != TouchFxTarget.Hands) ProbePca(requestPermission: true);
            StateChanged?.Invoke();
        }
        public void SetPreset(TouchFxPreset p) { Preset = p; StateChanged?.Invoke(); }
        public void SetRateScale(float v) { RateScale = Mathf.Clamp(v, 0.1f, 3f); }
        public void SetSizeScale(float v) { SizeScale = Mathf.Clamp(v, 0.3f, 3f); }

        // PCA probe: permission + Camera2 enumeration only. No frames are
        // read in this prototype, so no person recognition happens yet.
        public void ProbePca(bool requestPermission)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            const string kPerm = "horizonos.permission.HEADSET_CAMERA";
            if (!Permission.HasUserAuthorizedPermission(kPerm))
            {
                PcaStatus = "PCA 권한 없음 (HEADSET_CAMERA)";
                if (requestPermission)
                {
                    var cb = new PermissionCallbacks();
                    cb.PermissionGranted += _ => { EnumerateCameras(); StateChanged?.Invoke(); };
                    cb.PermissionDenied += _ =>
                    { PcaStatus = "PCA 권한 거부됨. 설정>앱>XR Brush>권한에서 허용해 보세요."; StateChanged?.Invoke(); };
                    Permission.RequestUserPermission(kPerm, cb);
                }
                StateChanged?.Invoke();
                return;
            }
            EnumerateCameras();
#else
            PcaStatus = "PCA는 퀘스트 실기에서만 확인 가능";
#endif
            StateChanged?.Invoke();
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private void EnumerateCameras()
        {
            try
            {
                using (var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
                using (var activity = player.GetStatic<AndroidJavaObject>("currentActivity"))
                using (var mgr = activity.Call<AndroidJavaObject>("getSystemService", "camera"))
                {
                    string[] ids = mgr.Call<string[]>("getCameraIdList");
                    PcaStatus = $"PCA 권한 OK, 카메라 {ids.Length}개 [{string.Join(",", ids)}]. 프레임/인물은 다음 단계.";
                }
            }
            catch (Exception e)
            {
                PcaStatus = "PCA 카메라 열거 실패: " + e.Message;
            }
        }
#endif

        private bool TryHandPos(bool left, out Vector3 pos)
        {
            pos = Vector3.zero;
            if (m_Hands == null || !m_Hands.running)
            {
                m_HandList.Clear();
                SubsystemManager.GetSubsystems(m_HandList);
                m_Hands = null;
                foreach (var s in m_HandList) if (s.running) { m_Hands = s; break; }
                if (m_Hands == null) return false;
            }
            XRHand hand = left ? m_Hands.leftHand : m_Hands.rightHand;
            if (!hand.isTracked) return false;
            XRHandJoint palm = hand.GetJoint(XRHandJointID.Palm);
            if (!palm.TryGetPose(out Pose pose)) return false;
            pos = pose.position;
            return true;
        }

        private void Update()
        {
            if (!IsOn || m_Ps == null) return;
            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt <= 0f) return;

            var emitters = new List<(Vector3 pos, float speed, float ring)>();
            if (Target != TouchFxTarget.Person)
            {
                // Hands first; controllers as fallback per side.
                for (int side = 0; side < 2; side++)
                {
                    Vector3 pos;
                    bool ok = TryHandPos(side == 0, out pos);
                    if (!ok && InputManager.m_Instance != null)
                    {
                        Transform t = side == 0
                            ? InputManager.m_Instance.GetWandControllerAttachPoint()
                            : InputManager.m_Instance.GetBrushControllerAttachPoint();
                        if (t != null) { pos = t.position; ok = true; }
                    }
                    if (!ok) { m_PrevValid[side] = false; continue; }
                    float speed = m_PrevValid[side]
                        ? Vector3.Distance(pos, m_PrevPos[side]) / dt : 0f;
                    m_PrevPos[side] = pos; m_PrevValid[side] = true;
                    emitters.Add((pos, speed, 0.03f));
                }
            }
            if (Target != TouchFxTarget.Hands)
            {
                // Person-front placeholder ring: 1.6 m ahead of the headset,
                // chest height. Replaced by segmentation outline later.
                Camera cam = App.VrSdk != null ? App.VrSdk.GetVrCamera() : Camera.main;
                if (cam != null)
                {
                    Vector3 fwd = cam.transform.forward; fwd.y = 0f;
                    if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;
                    fwd.Normalize();
                    Vector3 center = cam.transform.position + fwd * 1.6f;
                    center.y = Mathf.Max(0.4f, cam.transform.position.y - 0.35f);
                    float speed = m_PrevValid[2]
                        ? Vector3.Distance(center, m_PrevPos[2]) / dt : 0f;
                    m_PrevPos[2] = center; m_PrevValid[2] = true;
                    emitters.Add((center, speed, 0.45f));
                }
            }
            if (emitters.Count == 0) return;

            float audio = Mathf.Clamp01(AudioCaptureManager.CurrentLevel01);
            var def = Def(Preset);
            foreach (var e in emitters)
            {
                float follow = Mathf.Clamp01(e.speed / 1.2f);
                float drive;
                switch (Mode)
                {
                    case TouchFxMode.Audio: drive = 0.15f + audio * 1.6f; break;
                    case TouchFxMode.Follow: drive = 0.25f + follow * 1.8f; break;
                    default: drive = 0.2f + audio * 1.2f + follow * 1.2f; break;
                }
                m_EmitAccum += def.Rate * RateScale * drive * dt / emitters.Count;
                int count = Mathf.FloorToInt(m_EmitAccum);
                if (count <= 0) continue;
                m_EmitAccum -= count;
                count = Mathf.Min(count, 240);
                float sizeBoost = Mode == TouchFxMode.Follow ? 1f : 1f + audio * 1.5f;
                for (int i = 0; i < count; i++)
                {
                    Vector3 offset = UnityEngine.Random.insideUnitSphere * e.ring;
                    if (e.ring > 0.1f) offset.y *= 1.6f; // tall ring around person
                    var ep = new ParticleSystem.EmitParams
                    {
                        position = e.pos + offset,
                        velocity = UnityEngine.Random.insideUnitSphere * def.Speed
                            + Vector3.up * def.Rise
                            + (Mode != TouchFxMode.Audio
                                ? Vector3.up * follow * 0.2f : Vector3.zero),
                        startLifetime = def.Life * UnityEngine.Random.Range(0.6f, 1.3f),
                        startSize = def.Size * SizeScale * sizeBoost
                            * UnityEngine.Random.Range(0.7f, 1.4f),
                        startColor = def.Colors[UnityEngine.Random.Range(0, def.Colors.Length)],
                    };
                    m_Ps.Emit(ep, 1);
                }
            }
        }
    }
}
