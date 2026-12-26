// TouchDesigner-style particles (stage 2).
// Opt-in, default OFF. Emitters follow the wearer's hands (XRHandSubsystem
// palm joints, Meta aim InputDevice fallback) or tracked controllers,
// and/or moving-person outlines ahead of the headset. No guide ring and no
// centre placeholder: person particles emit only on motion-blob boundary
// cells, on a world-anchored, smoothed plane so they do not chase the
// headset or fill the centre of view. PCA opens the
// passthrough camera via Camera2 (HEADSET_CAMERA permission) and runs
// frame-difference motion detection on the Y plane. Moving regions emit
// particles on a plane 1.5 m ahead -- a motion silhouette approximation,
// NOT ML person segmentation: still people fade into the background model,
// headset motion suppresses detection, distance is fixed.
// Audio path is read-only: level comes from AudioCaptureManager.CurrentLevel01
// (verified stage4-audio-fix2 path), nothing here touches capture.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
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
    // A: particles spread outward from the silhouette outline.
    // B: point-cloud avatar filling the whole body (Kinect/TD style).
    // B is a PCA motion-mask approximation, NOT depth-camera capture:
    // no true depth, still people fade, detail is mask resolution.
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
                ? "점구름 아바타: 몸 전체를 점으로 채워요 (움직임 마스크 근사)"
                : "윤곽선: 실루엣 가장자리에서 바깥으로 퍼져요";
            StateChanged?.Invoke();
        }
        public int PanelPage { get; private set; }
        public void ChangePanelPage(int delta)
        {
            PanelPage = (PanelPage + delta + 3) % 3;
            StateChanged?.Invoke();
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
        public string PersonState =>
            !PcaFramesFlowing ? "인물: 카메라 프레임 없음 (패스스루/권한 확인)" :
            MotionBlobCount > 0 ? $"인물: 움직임 덩어리 {MotionBlobCount}개 윤곽에 파티클" :
            "인물: 움직임 없음 — 가만히 있으면 배경에 흡수돼요, 움직여 보세요";
        public bool PcaFramesFlowing =>
            m_LastFrameTicks != 0 &&
            DateTime.UtcNow.Ticks - m_LastFrameTicks < TimeSpan.TicksPerSecond;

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
            if (def.Curl <= 0f && def.Vortex <= 0f && def.Gravity == 0f && def.Drag <= 0f)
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
                Status = "인물앞 켜짐. 링은 없어요.\n앞사람이 움직이면 그 윤곽 가장자리에만 파티클이 붙어요.";
                ProbePca(requestPermission: true);
            }
            else
            {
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

        // PCA: HEADSET_CAMERA permission, then Camera2 frame capture.
        // Passthrough must be enabled on the headset for frames to flow
        // (Meta requirement, Horizon OS v74+, Quest 3/3S).
        public void ProbePca(bool requestPermission)
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            const string kPerm = "horizonos.permission.HEADSET_CAMERA";
            if (!Permission.HasUserAuthorizedPermission(kPerm))
            {
                PcaStatus = "PCA: 카메라 권한 없음\n권한 창이 뜨면 허용해 주세요";
                if (requestPermission)
                {
                    var cb = new PermissionCallbacks();
                    cb.PermissionGranted += _ =>
                    {
                        PcaStatus = "PCA: 권한 허용됨\n카메라 여는 중...";
                        StartPcaCamera();
                        StateChanged?.Invoke();
                    };
                    cb.PermissionDenied += _ =>
                    {
                        PcaStatus = "PCA: 권한 거부됨\n설정 > 앱 > XR Brush > 권한\n> 헤드셋 카메라 허용 후 다시 눌러 주세요";
                        StateChanged?.Invoke();
                    };
                    Permission.RequestUserPermission(kPerm, cb);
                }
                StateChanged?.Invoke();
                return;
            }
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
            m_MotionCells.Clear();
            m_MotionBlobs.Clear(); m_BlobCells.Clear();
            m_BackgroundInit = false;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        private void StartPcaCamera()
        {
            if (m_CamRunning || m_CamStarting) return;
            m_CamStarting = true;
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
                    // Quest 3 passthrough RGB cameras are typically 50/51;
                    // prefer 50, else first id. The status line shows which.
                    chosenId = Array.IndexOf(ids, "50") >= 0 ? "50" : ids[0];
                    PcaStatus = $"PCA: 카메라 [{allIds}] 중 {chosenId} 여는 중...";
                    mgr.Call("openCamera", chosenId, new DeviceCallback(this), m_CamHandler);
                }
            }
            catch (Exception e)
            {
                m_CamStarting = false;
                PcaStatus = "PCA: 카메라 열기 실패\n" + e.Message +
                    "\n패스스루가 켜져 있는지 확인해 주세요";
                StopPcaCamera();
            }
        }

        private class DeviceCallback : AndroidJavaProxy
        {
            private readonly TouchParticleManager m_Mgr;
            public DeviceCallback(TouchParticleManager mgr)
                : base("android.hardware.camera2.CameraDevice$StateCallback") { m_Mgr = mgr; }

            public void onOpened(AndroidJavaObject device)
            {
                try
                {
                    m_Mgr.m_CamDevice = device;
                    using (var surface = m_Mgr.m_ImageReader.Call<AndroidJavaObject>("getSurface"))
                    using (var list = new AndroidJavaObject("java.util.ArrayList"))
                    {
                        list.Call<bool>("add", surface);
                        device.Call("createCaptureSession", list,
                            new SessionCallback(m_Mgr), m_Mgr.m_CamHandler);
                    }
                    m_Mgr.m_PendingPcaStatus = "PCA: 카메라 열림\n촬영 세션 만드는 중...";
                }
                catch (Exception e)
                {
                    m_Mgr.m_PendingPcaStatus = "PCA: 세션 생성 실패\n" + e.Message;
                }
            }

            public void onDisconnected(AndroidJavaObject device)
            {
                m_Mgr.m_PendingPcaStatus = "PCA: 카메라 연결 끊김\n인물앞 버튼을 다시 눌러 주세요";
                m_Mgr.m_CamRunning = false; m_Mgr.m_CamStarting = false;
            }

            public void onError(AndroidJavaObject device, int error)
            {
                m_Mgr.m_PendingPcaStatus = $"PCA: 카메라 오류 {error}\n패스스루 켜짐/권한 확인 후 다시 눌러 주세요";
                m_Mgr.m_CamRunning = false; m_Mgr.m_CamStarting = false;
            }
        }

        private class SessionCallback : AndroidJavaProxy
        {
            private readonly TouchParticleManager m_Mgr;
            public SessionCallback(TouchParticleManager mgr)
                : base("android.hardware.camera2.CameraCaptureSession$StateCallback") { m_Mgr = mgr; }

            public void onConfigured(AndroidJavaObject session)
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
                    m_Mgr.m_PendingPcaStatus = "PCA: 프레임 받는 중\n앞에서 움직여 보세요";
                }
                catch (Exception e)
                {
                    m_Mgr.m_PendingPcaStatus = "PCA: 촬영 시작 실패\n" + e.Message;
                    m_Mgr.m_CamStarting = false;
                }
            }

            public void onConfigureFailed(AndroidJavaObject session)
            {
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
                    if (image == null) return;
                    m_Mgr.ReadYPlane(image);
                }
                catch { /* drop frame; status shows frame flow */ }
                finally
                {
                    try { image?.Call("close"); } catch { }
                    image?.Dispose();
                }
            }
        }

        // Camera thread: copy Y plane into the motion grid. The plane
        // buffer is direct, so read it via its native address (passing a
        // managed byte[] to Java would copy in and never come back).
        private void ReadYPlane(AndroidJavaObject image)
        {
            int width = image.Call<int>("getWidth");
            int height = image.Call<int>("getHeight");
            using (var planes = image.Call<AndroidJavaObject>("getPlanes"))
            using (var arrayClass = new AndroidJavaClass("java.lang.reflect.Array"))
            using (var plane = arrayClass.CallStatic<AndroidJavaObject>("get", planes, 0))
            using (var buffer = plane.Call<AndroidJavaObject>("getBuffer"))
            {
                int rowStride = plane.Call<int>("getRowStride");
                int pixelStride = plane.Call<int>("getPixelStride");
                IntPtr addr;
                unsafe
                {
                    addr = (IntPtr)AndroidJNI.GetDirectBufferAddress(buffer.GetRawObject());
                }
                if (addr == IntPtr.Zero || width <= 0 || height <= 0) return;
                var row = new byte[width * Math.Max(1, pixelStride)];
                lock (m_GridLock)
                {
                    for (int gy = 0; gy < GridH; gy++)
                    {
                        int srcY = gy * height / GridH;
                        Marshal.Copy(addr + srcY * rowStride, row, 0, row.Length);
                        for (int gx = 0; gx < GridW; gx++)
                        {
                            int srcX = gx * width / GridW;
                            m_Grid[gy * GridW + gx] = row[srcX * pixelStride];
                        }
                    }
                }
            }
            Interlocked.Increment(ref m_FrameCount);
            m_LastFrameTicks = DateTime.UtcNow.Ticks;
        }
#endif

        // Main thread, ~15 Hz: background model + motion cells.
        private void ProcessMotion()
        {
            if (!PcaFramesFlowing) { m_MotionCells.Clear(); m_MotionBlobs.Clear(); m_BlobCells.Clear(); return; }
            if (Time.time - m_LastMotionProcess < 0.066f) return;
            m_LastMotionProcess = Time.time;
            byte[] snapshot;
            lock (m_GridLock) snapshot = (byte[])m_Grid.Clone();
            if (!m_BackgroundInit)
            {
                for (int i = 0; i < snapshot.Length; i++) m_Background[i] = snapshot[i];
                m_BackgroundInit = true;
                return;
            }
            m_MotionCells.Clear();
            m_MotionBlobs.Clear(); m_BlobCells.Clear();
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
            // Connected components (4-neighbour BFS) = one blob per
            // separated moving person/object, up to a sane cap.
            var visited = new bool[snapshot.Length];
            var queue = new Queue<int>();
            for (int start = 0; start < snapshot.Length; start++)
            {
                if (!mask[start] || visited[start]) continue;
                var blob = new List<Vector2>();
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
                    m_MotionCells.Add(cell);
                    allCells.Add(cell);
                    // Boundary only: a cell touching non-motion is on the
                    // outline. Interior cells never emit, so particles hug
                    // the silhouette edge instead of filling the person.
                    bool boundary =
                        gx == 0 || !mask[i - 1] || gx == GridW - 1 || !mask[i + 1] ||
                        gy == 0 || !mask[i - GridW] || gy == GridH - 1 || !mask[i + GridW];
                    if (boundary) blob.Add(cell);
                    if (gx > 0 && mask[i - 1] && !visited[i - 1]) { visited[i - 1] = true; queue.Enqueue(i - 1); }
                    if (gx < GridW - 1 && mask[i + 1] && !visited[i + 1]) { visited[i + 1] = true; queue.Enqueue(i + 1); }
                    if (gy > 0 && mask[i - GridW] && !visited[i - GridW]) { visited[i - GridW] = true; queue.Enqueue(i - GridW); }
                    if (gy < GridH - 1 && mask[i + GridW] && !visited[i + GridW]) { visited[i + GridW] = true; queue.Enqueue(i + GridW); }
                }
                if (blob.Count >= 3 && m_MotionBlobs.Count < 8)
                {
                    m_MotionBlobs.Add(blob);
                    m_BlobCells.Add(allCells);
                }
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
            if (!IsOn || m_Ps == null) return;
            float dt = Mathf.Min(Time.deltaTime, 0.05f);
            if (dt <= 0f) return;

            ProcessMotion();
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
                    bool motionActive = PcaFramesFlowing && m_MotionBlobs.Count > 0;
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
