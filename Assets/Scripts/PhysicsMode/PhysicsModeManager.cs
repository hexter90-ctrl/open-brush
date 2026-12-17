// Physics mode (v4): AirDraw-style gravity for strokes.
//
// Each batched stroke becomes one rigid body approximated by a bounding
// sphere (centre + radius from its control-point bounds). Bodies are
// simulated in scene space (the space canvas LocalPose lives in), so
// gravity is scene-down and the floor is a horizontal plane at
// FloorHeight, regardless of which layer a stroke is on. The resulting
// rigid transform is converted back into each stroke's canvas space and
// applied to its batched geometry in place, exactly like the prompt
// animation stroke offsets: control points are NOT updated, so the
// sketch data keeps the original pose until Bake() is pressed (or the
// sketch is saved, which bakes first so what you see is what is saved).
//
// Deliberate approximations for Quest performance:
// - sphere colliders only (no per-segment / mesh collision), so long
//   strokes rest on their bounding sphere and can interpenetrate visually
// - at most kMaxBodies strokes simulate at once (O(n^2) pair checks)
// - non-batched strokes (particles, hulls, etc.) are skipped
// - canvas transforms are captured when a body is created; moving a
//   layer / the whole sketch while physics runs will offset bodies

using System;
using System.Collections.Generic;
using UnityEngine;

namespace TiltBrush
{
    public class PhysicsModeManager : MonoBehaviour
    {
        private const int kMaxBodies = 250;
        private const float kRestitution = 0.25f;
        private const float kFloorFriction = 0.8f; // velocity kept per contact step
        private const float kSleepSpeed = 0.05f;
        private const float kSleepDelay = 0.6f;

        private static PhysicsModeManager s_Instance;

        public static PhysicsModeManager Instance
        {
            get
            {
                if (s_Instance == null)
                {
                    var go = new GameObject("PhysicsModeManager");
                    DontDestroyOnLoad(go);
                    s_Instance = go.AddComponent<PhysicsModeManager>();
                }
                return s_Instance;
            }
        }

        private class Body
        {
            public Stroke Stroke;
            public CanvasScript Canvas;
            public TrTransform CanvasPose; // captured at creation
            public Vector3 CenterScene;    // current centre, scene space
            public Vector3 StartCenterScene;
            public float Radius;           // scene-space bounding sphere radius
            public Vector3 Velocity;
            public Quaternion Rotation = Quaternion.identity;
            public Vector3 AngularVelocity; // axis * radians/sec, scene space
            public TrTransform AppliedCanvas = TrTransform.identity;
            public bool Sleeping;
            public float StillTime;
            public bool Supported;
        }

        private readonly List<Body> m_Bodies = new List<Body>();
        private readonly HashSet<Stroke> m_BodyStrokes = new HashSet<Stroke>();
        private GameObject m_FloorVisual;
        private float m_RescanTimer;

        public bool IsRunning { get; private set; }
        public bool DropAllMode { get; private set; }
        public int BodyCount => m_Bodies.Count;
        public float Gravity { get; private set; } = 9.8f;
        public float FloorHeight { get; private set; } = -1.0f;
        public bool FloorVisible { get; private set; } = true;

        public event Action StateChanged;

        private void Awake()
        {
            if (s_Instance != null && s_Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            s_Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        // ---- Public control ----

        /// Starts physics on every eligible stroke; strokes drawn later
        /// join automatically while running.
        public string DropAll()
        {
            return StartPhysics(dropAll: true);
        }

        /// Starts physics on the current selection only.
        public string DropSelected()
        {
            return StartPhysics(dropAll: false);
        }

        private string StartPhysics(bool dropAll)
        {
            // Prompt animation offsets would fight the physics transforms.
            if (PromptAnimationManager.Instance.IsPlaying)
            {
                PromptAnimationManager.Instance.Pause();
            }
            DropAllMode = dropAll;
            int added = CollectBodies(dropAll);
            IsRunning = true;
            UpdateFloorVisual();
            StateChanged?.Invoke();
            if (m_Bodies.Count == 0)
            {
                return dropAll
                    ? "물리를 적용할 획이 없어요. 먼저 그려 보세요."
                    : "선택한 획이 없어요. 획을 선택한 뒤 다시 눌러 주세요.";
            }
            string cap = m_Bodies.Count >= kMaxBodies
                ? $" (성능을 위해 최대 {kMaxBodies}개까지만)"
                : "";
            return $"물리 시작: 획 {m_Bodies.Count}개{cap}. 새로 그린 획도 떨어져요.";
        }

        /// Freezes bodies where they are (offsets kept) or resumes.
        public string ToggleFreeze()
        {
            if (m_Bodies.Count == 0)
            {
                return "먼저 Drop All 또는 Drop Selected를 눌러 주세요.";
            }
            IsRunning = !IsRunning;
            if (IsRunning)
            {
                foreach (var body in m_Bodies)
                {
                    body.Sleeping = false;
                    body.StillTime = 0f;
                }
            }
            UpdateFloorVisual();
            StateChanged?.Invoke();
            return IsRunning ? "물리 재개했어요." : "물리를 멈췄어요. 위치는 그대로 유지돼요.";
        }

        /// Restores every stroke to its original pose and clears bodies.
        public string ResetAll()
        {
            foreach (var body in m_Bodies)
            {
                ApplyBodyTransform(body, TrTransform.identity);
            }
            m_Bodies.Clear();
            m_BodyStrokes.Clear();
            IsRunning = false;
            UpdateFloorVisual();
            StateChanged?.Invoke();
            return "원위치로 되돌렸어요.";
        }

        /// Bakes current physics positions into the sketch data (control
        /// points), so saving keeps them. Bodies are cleared afterwards;
        /// press Drop again to keep playing from the baked pose.
        public string Bake()
        {
            int baked = BakeInternal();
            StateChanged?.Invoke();
            return baked > 0
                ? $"획 {baked}개의 위치를 스케치에 굳혔어요. 저장하면 유지돼요."
                : "굳힐 물리 위치가 없어요.";
        }

        private int BakeInternal()
        {
            int baked = 0;
            foreach (var body in m_Bodies)
            {
                if (body.Stroke == null)
                {
                    continue;
                }
                // Undo the geometry-only offset, then re-apply it with
                // control points updated so the sketch data matches.
                if (body.Stroke.TransformGeometryInPlace(
                        body.AppliedCanvas.inverse, updateControlPoints: false) &&
                    body.Stroke.TransformGeometryInPlace(
                        body.AppliedCanvas, updateControlPoints: true))
                {
                    baked++;
                }
                body.AppliedCanvas = TrTransform.identity;
            }
            m_Bodies.Clear();
            m_BodyStrokes.Clear();
            IsRunning = false;
            UpdateFloorVisual();
            return baked;
        }

        /// Called before a sketch snapshot/save: bake so the saved file
        /// matches what is on screen instead of snapping back.
        public void PrepareForSave()
        {
            if (m_Bodies.Count > 0)
            {
                BakeInternal();
                StateChanged?.Invoke();
            }
        }

        public void SetGravity(float gravity)
        {
            Gravity = Mathf.Clamp(gravity, 0f, 30f);
            WakeAll();
        }

        public void SetFloorHeight(float height)
        {
            FloorHeight = Mathf.Clamp(height, -3f, 2f);
            WakeAll();
            UpdateFloorVisual();
        }

        public string ToggleFloorVisible()
        {
            FloorVisible = !FloorVisible;
            UpdateFloorVisual();
            StateChanged?.Invoke();
            return FloorVisible ? "바닥 표시를 켰어요." : "바닥 표시를 껐어요.";
        }

        private void WakeAll()
        {
            foreach (var body in m_Bodies)
            {
                body.Sleeping = false;
                body.StillTime = 0f;
            }
        }

        // ---- Body collection ----

        private int CollectBodies(bool dropAll)
        {
            var candidates = new List<Stroke>();
            if (dropAll)
            {
                if (SketchMemoryScript.m_Instance != null)
                {
                    candidates.AddRange(SketchMemoryScript.m_Instance.GetMemoryList);
                }
            }
            else if (SelectionManager.m_Instance != null)
            {
                candidates.AddRange(SelectionManager.m_Instance.SelectedStrokes);
            }

            int added = 0;
            foreach (var stroke in candidates)
            {
                if (m_Bodies.Count >= kMaxBodies)
                {
                    break;
                }
                if (TryAddBody(stroke))
                {
                    added++;
                }
            }
            return added;
        }

        private bool TryAddBody(Stroke stroke)
        {
            if (stroke == null || m_BodyStrokes.Contains(stroke) ||
                !stroke.CanTransformGeometryInPlace || !stroke.IsGeometryEnabled)
            {
                return false;
            }
            var points = stroke.m_ControlPoints;
            if (points == null || points.Length == 0)
            {
                return false;
            }
            var canvas = SafeCanvas(stroke);
            if (canvas == null)
            {
                return false;
            }
            var bounds = new Bounds(points[0].m_Pos, Vector3.zero);
            for (int i = 1; i < points.Length; i++)
            {
                bounds.Encapsulate(points[i].m_Pos);
            }
            TrTransform canvasPose = canvas.LocalPose;
            float scale = Mathf.Max(Mathf.Abs(canvasPose.scale), 0.001f);
            var body = new Body
            {
                Stroke = stroke,
                Canvas = canvas,
                CanvasPose = canvasPose,
                CenterScene = canvasPose * bounds.center,
                Radius = Mathf.Clamp(bounds.extents.magnitude * scale, 0.02f, 2f),
            };
            body.StartCenterScene = body.CenterScene;
            m_Bodies.Add(body);
            m_BodyStrokes.Add(stroke);
            return true;
        }

        private static CanvasScript SafeCanvas(Stroke stroke)
        {
            try
            {
                var canvas = stroke.Canvas;
                if (canvas == App.Scene.SelectionCanvas &&
                    stroke.m_PreviousCanvas != null)
                {
                    canvas = stroke.m_PreviousCanvas;
                }
                return canvas;
            }
            catch (Exception)
            {
                return stroke.m_BatchSubset?.Canvas;
            }
        }

        // ---- Simulation ----

        private void Update()
        {
            if (!IsRunning || m_Bodies.Count == 0)
            {
                return;
            }
            // Strokes drawn while physics runs join in (Drop All mode).
            if (DropAllMode)
            {
                m_RescanTimer -= Time.deltaTime;
                if (m_RescanTimer <= 0f)
                {
                    m_RescanTimer = 0.5f;
                    if (CollectBodies(dropAll: true) > 0)
                    {
                        StateChanged?.Invoke();
                    }
                }
            }

            float dt = Mathf.Min(Time.deltaTime, 1f / 30f);
            if (dt <= 0f)
            {
                return;
            }
            const int kSubsteps = 2;
            float step = dt / kSubsteps;
            for (int s = 0; s < kSubsteps; s++)
            {
                StepPhysics(step);
            }
            foreach (var body in m_Bodies)
            {
                if (!body.Sleeping)
                {
                    ApplyBodyTransform(body, DesiredCanvasTransform(body));
                }
            }
        }

        private void StepPhysics(float dt)
        {
            foreach (var body in m_Bodies)
            {
                body.Supported = false;
                if (body.Sleeping || body.Stroke == null)
                {
                    continue;
                }
                body.Velocity += Vector3.down * (Gravity * dt);
                body.CenterScene += body.Velocity * dt;
                float angSpeed = body.AngularVelocity.magnitude;
                if (angSpeed > 0.001f)
                {
                    var delta = Quaternion.AngleAxis(
                        angSpeed * dt * Mathf.Rad2Deg,
                        body.AngularVelocity / angSpeed);
                    body.Rotation = delta * body.Rotation;
                }
                // Floor plane.
                float floorY = FloorHeight + body.Radius;
                if (body.CenterScene.y < floorY)
                {
                    body.CenterScene.y = floorY;
                    body.Supported = true;
                    if (body.Velocity.y < 0f)
                    {
                        body.Velocity.y = -body.Velocity.y * kRestitution;
                        if (Mathf.Abs(body.Velocity.y) < 0.15f)
                        {
                            body.Velocity.y = 0f;
                        }
                    }
                    body.Velocity.x *= kFloorFriction;
                    body.Velocity.z *= kFloorFriction;
                    body.AngularVelocity *= kFloorFriction;
                }
            }

            // Sphere-sphere collisions (positional + simple impulse).
            for (int i = 0; i < m_Bodies.Count; i++)
            {
                var a = m_Bodies[i];
                if (a.Stroke == null)
                {
                    continue;
                }
                for (int j = i + 1; j < m_Bodies.Count; j++)
                {
                    var b = m_Bodies[j];
                    if (b.Stroke == null || (a.Sleeping && b.Sleeping))
                    {
                        continue;
                    }
                    Vector3 delta = b.CenterScene - a.CenterScene;
                    float minDist = a.Radius + b.Radius;
                    float distSq = delta.sqrMagnitude;
                    if (distSq >= minDist * minDist || distSq < 1e-8f)
                    {
                        continue;
                    }
                    float dist = Mathf.Sqrt(distSq);
                    Vector3 normal = delta / dist;
                    float penetration = minDist - dist;
                    // Sleeping bodies act as static supports.
                    float aShare = a.Sleeping ? 0f : (b.Sleeping ? 1f : 0.5f);
                    float bShare = b.Sleeping ? 0f : (a.Sleeping ? 1f : 0.5f);
                    a.CenterScene -= normal * (penetration * aShare);
                    b.CenterScene += normal * (penetration * bShare);
                    if (normal.y > 0.5f)
                    {
                        b.Supported = true;
                    }
                    else if (normal.y < -0.5f)
                    {
                        a.Supported = true;
                    }
                    Vector3 relVel = b.Velocity - a.Velocity;
                    float velAlongNormal = Vector3.Dot(relVel, normal);
                    if (velAlongNormal < 0f)
                    {
                        float impulse = -(1f + kRestitution) * velAlongNormal;
                        if (!a.Sleeping)
                        {
                            a.Velocity -= normal * (impulse * aShare * 2f * 0.5f);
                        }
                        if (!b.Sleeping)
                        {
                            b.Velocity += normal * (impulse * bShare * 2f * 0.5f);
                        }
                        // A little spin from off-centre contact.
                        Vector3 tangent = relVel - normal * velAlongNormal;
                        if (!a.Sleeping)
                        {
                            a.AngularVelocity += Vector3.Cross(normal, tangent) * 0.3f;
                        }
                        if (!b.Sleeping)
                        {
                            b.AngularVelocity -= Vector3.Cross(normal, tangent) * 0.3f;
                        }
                    }
                    if (a.Sleeping && b.Velocity.sqrMagnitude > 0.25f)
                    {
                        a.Sleeping = false;
                    }
                    if (b.Sleeping && a.Velocity.sqrMagnitude > 0.25f)
                    {
                        b.Sleeping = false;
                    }
                }
            }

            // Sleep when slow and supported, so piles settle.
            foreach (var body in m_Bodies)
            {
                if (body.Sleeping)
                {
                    continue;
                }
                bool still = body.Velocity.sqrMagnitude < kSleepSpeed * kSleepSpeed &&
                             body.AngularVelocity.sqrMagnitude < 0.04f;
                if (still && body.Supported)
                {
                    body.StillTime += dt;
                    if (body.StillTime >= kSleepDelay)
                    {
                        body.Sleeping = true;
                        body.Velocity = Vector3.zero;
                        body.AngularVelocity = Vector3.zero;
                        ApplyBodyTransform(body, DesiredCanvasTransform(body));
                    }
                }
                else
                {
                    body.StillTime = 0f;
                }
            }
        }

        private TrTransform DesiredCanvasTransform(Body body)
        {
            // Rigid transform about the body's start centre, in scene space,
            // converted into the stroke's canvas space.
            var scene = TrTransform.T(body.CenterScene) *
                        TrTransform.R(body.Rotation) *
                        TrTransform.T(-body.StartCenterScene);
            return body.CanvasPose.inverse * scene * body.CanvasPose;
        }

        private void ApplyBodyTransform(Body body, TrTransform absoluteCanvas)
        {
            if (body.Stroke == null || !absoluteCanvas.IsFinite() ||
                TrTransform.Approximately(absoluteCanvas, body.AppliedCanvas))
            {
                return;
            }
            var delta = absoluteCanvas * body.AppliedCanvas.inverse;
            if (body.Stroke.TransformGeometryInPlace(delta, updateControlPoints: false))
            {
                body.AppliedCanvas = absoluteCanvas;
            }
        }

        // ---- Floor visual ----

        private void UpdateFloorVisual()
        {
            bool show = FloorVisible && (IsRunning || m_Bodies.Count > 0);
            if (!show)
            {
                if (m_FloorVisual != null)
                {
                    m_FloorVisual.SetActive(false);
                }
                return;
            }
            if (m_FloorVisual == null)
            {
                m_FloorVisual = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                m_FloorVisual.name = "PhysicsFloor";
                var collider = m_FloorVisual.GetComponent<Collider>();
                if (collider != null)
                {
                    Destroy(collider);
                }
                var renderer = m_FloorVisual.GetComponent<MeshRenderer>();
                var shader = Shader.Find("Universal Render Pipeline/Unlit") ??
                             Shader.Find("Unlit/Color");
                if (shader != null)
                {
                    var material = new Material(shader);
                    var color = new Color(0.2f, 0.7f, 1f, 0.25f);
                    if (material.HasProperty("_BaseColor"))
                    {
                        material.SetColor("_BaseColor", color);
                    }
                    if (material.HasProperty("_Color"))
                    {
                        material.SetColor("_Color", color);
                    }
                    material.SetFloat("_Surface", 1f); // transparent, if URP
                    material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    material.SetInt("_ZWrite", 0);
                    material.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                    renderer.material = material;
                }
                renderer.shadowCastingMode =
                    UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                // Scene space = parent space of the main canvas.
                var mainCanvas = App.Scene != null ? App.Scene.MainCanvas : null;
                if (mainCanvas != null && mainCanvas.transform.parent != null)
                {
                    m_FloorVisual.transform.SetParent(
                        mainCanvas.transform.parent, worldPositionStays: false);
                }
            }
            m_FloorVisual.SetActive(true);
            m_FloorVisual.transform.localPosition =
                new Vector3(0f, FloorHeight - 0.01f, 0f);
            m_FloorVisual.transform.localRotation = Quaternion.identity;
            m_FloorVisual.transform.localScale = new Vector3(6f, 0.01f, 6f);
        }
    }
}
