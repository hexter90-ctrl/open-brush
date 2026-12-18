// Physics mode (v4, extended in v5): AirDraw-style physics for strokes
// and placed objects (model/image/video/text widgets).
//
// Each stroke/widget becomes one rigid body approximated by a small set
// of spheres sampled along the stroke (or across the widget bounds), so
// long strokes and objects stack more plausibly than v4's single
// bounding sphere. Bodies simulate in scene space (the space canvas
// LocalPose lives in): gravity is scene-down (adjustable, including
// zero / reverse presets), the floor is a horizontal plane at
// FloorHeight, and optional walls come from the Quest guardian boundary
// when available, falling back to a manual room box. The Meta scene
// mesh (room mesh) is not exposed through this project's OpenXR
// features, so guardian walls + floor/ceiling are the room collision.
//
// v5 additions:
// - push / grab / throw bodies with controllers and tracked hands
//   (XRHandSubsystem palm + pinch; controllers via InputManager, which
//   the hand bridge also routes hands into)
// - widgets (imported models etc.) join as bodies and stack
// - adjustable restitution, friction, air drag, mass scale, spin
// - gravity presets: zero-G, moon, earth, reverse
//
// Stroke transforms are applied to batched geometry in place (control
// points untouched until Bake/save), exactly like v4. Widget transforms
// are written to GrabWidget.LocalTransform directly, so Bake is a no-op
// for them and Reset restores the captured start pose.
//
// Deliberate approximations for Quest performance:
// - sphere colliders only, at most kMaxBodies bodies, O(n^2) broadphase
// - non-batched strokes (particles, hulls, etc.) are skipped
// - canvas transforms are captured when a body is created; moving a
//   layer / the whole sketch while physics runs will offset bodies

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR;
using UnityEngine.XR.Hands;

namespace TiltBrush
{
    public class PhysicsModeManager : MonoBehaviour
    {
        private const int kMaxBodies = 250;
        private const int kMaxSubSpheres = 10;
        private const float kSleepSpeed = 0.05f;
        private const float kSleepDelay = 0.6f;
        private const float kInteractorRadius = 0.09f;
        private const float kCeilingHeight = 2.6f; // above floor plane
        private const float kManualRoomHalfExtent = 2.2f;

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

        private struct SubSphere
        {
            public Vector3 Offset; // from body centre, unrotated scene frame
            public float Radius;
        }

        private class Body
        {
            public Stroke Stroke;          // either Stroke or Widget is set
            public GrabWidget Widget;
            public CanvasScript Canvas;
            public TrTransform CanvasPose; // captured at creation
            public TrTransform WidgetStartLocal;
            public Vector3 CenterScene;
            public Vector3 StartCenterScene;
            public float Radius;           // bounding radius (broadphase)
            public readonly List<SubSphere> Spheres = new List<SubSphere>();
            public float BaseMass = 1f;
            public Vector3 Velocity;
            public Quaternion Rotation = Quaternion.identity;
            public Vector3 AngularVelocity; // axis * radians/sec, scene space
            public TrTransform AppliedCanvas = TrTransform.identity;
            public bool Sleeping;
            public float StillTime;
            public bool Supported;
            public int GrabbedBy = -1;
            public Vector3 GrabOffset;
            public float Mass(float scale) => Mathf.Max(0.05f, BaseMass * scale);
            public bool Alive => Stroke != null || Widget != null;
        }

        private class Interactor
        {
            public Vector3 PosScene;
            public Vector3 PrevPosScene;
            public Vector3 VelocityScene;
            public bool Active;
            public bool GrabHeld;
            public bool GrabWasHeld;
            public bool HasPrev;
        }

        private readonly List<Body> m_Bodies = new List<Body>();
        private readonly HashSet<Stroke> m_BodyStrokes = new HashSet<Stroke>();
        private readonly HashSet<GrabWidget> m_BodyWidgets =
            new HashSet<GrabWidget>();
        // 0 = wand controller, 1 = brush controller, 2 = left hand, 3 = right hand
        private readonly Interactor[] m_Interactors =
            { new Interactor(), new Interactor(), new Interactor(), new Interactor() };
        private GameObject m_FloorVisual;
        private float m_RescanTimer;
        private float m_BoundaryTimer;
        private readonly List<Vector3> m_WallPointsScene = new List<Vector3>();
        private XRHandSubsystem m_HandSubsystem;
        private float m_HandSearchTimer;

        public bool IsRunning { get; private set; }
        public bool DropAllMode { get; private set; }
        public int BodyCount => m_Bodies.Count;
        public float Gravity { get; private set; } = 9.8f;
        public float FloorHeight { get; private set; } = -1.0f;
        public bool FloorVisible { get; private set; } = true;
        public bool WallsEnabled { get; private set; } = true;
        public bool HandsEnabled { get; private set; } = true;
        public float Restitution { get; private set; } = 0.25f;
        public float Friction { get; private set; } = 0.6f;
        public float AirDrag { get; private set; } = 0.05f;
        public float MassScale { get; private set; } = 1f;
        public float SpinScale { get; private set; } = 1f;
        public bool HandTrackingSeen { get; private set; }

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

        public string DropAll()
        {
            return StartPhysics(dropAll: true);
        }

        public string DropSelected()
        {
            return StartPhysics(dropAll: false);
        }

        private string StartPhysics(bool dropAll)
        {
            if (PromptAnimationManager.Instance.IsPlaying)
            {
                PromptAnimationManager.Instance.Pause();
            }
            DropAllMode = dropAll;
            CollectBodies(dropAll);
            IsRunning = true;
            UpdateFloorVisual();
            StateChanged?.Invoke();
            if (m_Bodies.Count == 0)
            {
                return dropAll
                    ? "물리를 적용할 획/오브젝트가 없어요. 먼저 그려 보세요."
                    : "선택한 획/오브젝트가 없어요. 선택한 뒤 다시 눌러 주세요.";
            }
            string cap = m_Bodies.Count >= kMaxBodies
                ? $" (성능을 위해 최대 {kMaxBodies}개까지만)"
                : "";
            return $"물리 시작: {m_Bodies.Count}개{cap}. 손/컨트롤러로 밀고, " +
                   "그립/핀치로 집어 던질 수 있어요.";
        }

        public string ToggleFreeze()
        {
            if (m_Bodies.Count == 0)
            {
                return "먼저 Drop All 또는 Drop Selected를 눌러 주세요.";
            }
            IsRunning = !IsRunning;
            if (IsRunning)
            {
                WakeAll();
            }
            UpdateFloorVisual();
            StateChanged?.Invoke();
            return IsRunning ? "물리 재개했어요." : "물리를 멈췄어요. 위치는 그대로 유지돼요.";
        }

        public string ResetAll()
        {
            foreach (var body in m_Bodies)
            {
                if (body.Stroke != null)
                {
                    ApplyBodyTransform(body, TrTransform.identity);
                }
                else if (body.Widget != null)
                {
                    body.Widget.LocalTransform = body.WidgetStartLocal;
                }
            }
            ClearBodies();
            IsRunning = false;
            UpdateFloorVisual();
            StateChanged?.Invoke();
            return "원위치로 되돌렸어요.";
        }

        public string Bake()
        {
            int baked = BakeInternal();
            StateChanged?.Invoke();
            return baked > 0
                ? $"{baked}개의 위치를 스케치에 굳혔어요. 저장하면 유지돼요."
                : "굳힐 물리 위치가 없어요.";
        }

        private int BakeInternal()
        {
            int baked = 0;
            foreach (var body in m_Bodies)
            {
                if (body.Stroke != null)
                {
                    if (body.Stroke.TransformGeometryInPlace(
                            body.AppliedCanvas.inverse, updateControlPoints: false) &&
                        body.Stroke.TransformGeometryInPlace(
                            body.AppliedCanvas, updateControlPoints: true))
                    {
                        baked++;
                    }
                    body.AppliedCanvas = TrTransform.identity;
                }
                else if (body.Widget != null)
                {
                    baked++; // LocalTransform already holds the pose.
                }
            }
            ClearBodies();
            IsRunning = false;
            UpdateFloorVisual();
            return baked;
        }

        public void PrepareForSave()
        {
            if (m_Bodies.Count > 0)
            {
                BakeInternal();
                StateChanged?.Invoke();
            }
        }

        private void ClearBodies()
        {
            m_Bodies.Clear();
            m_BodyStrokes.Clear();
            m_BodyWidgets.Clear();
        }

        // ---- Parameters ----

        public void SetGravity(float gravity)
        {
            Gravity = Mathf.Clamp(gravity, -20f, 20f);
            WakeAll();
        }

        public string SetGravityPreset(int preset)
        {
            switch (preset)
            {
                case 0: SetGravity(0f); break;
                case 1: SetGravity(1.6f); break;
                case 2: SetGravity(9.8f); break;
                default: SetGravity(-9.8f); break;
            }
            StateChanged?.Invoke();
            string[] names = { "무중력", "달 중력", "지구 중력", "역중력(천장으로)" };
            return $"중력: {names[Mathf.Clamp(preset, 0, 3)]} ({Gravity:0.0})";
        }

        public void SetFloorHeight(float height)
        {
            FloorHeight = Mathf.Clamp(height, -3f, 2f);
            WakeAll();
            UpdateFloorVisual();
        }

        public void SetRestitution(float value) =>
            Restitution = Mathf.Clamp01(value);

        public void SetFriction(float value) =>
            Friction = Mathf.Clamp01(value);

        public void SetAirDrag(float value) =>
            AirDrag = Mathf.Clamp(value, 0f, 2f);

        public void SetMassScale(float value) =>
            MassScale = Mathf.Clamp(value, 0.1f, 5f);

        public void SetSpinScale(float value) =>
            SpinScale = Mathf.Clamp(value, 0f, 2f);

        public string ToggleFloorVisible()
        {
            FloorVisible = !FloorVisible;
            UpdateFloorVisual();
            StateChanged?.Invoke();
            return FloorVisible ? "바닥 표시를 켰어요." : "바닥 표시를 껐어요.";
        }

        public string ToggleWalls()
        {
            WallsEnabled = !WallsEnabled;
            m_BoundaryTimer = 0f;
            WakeAll();
            StateChanged?.Invoke();
            return WallsEnabled
                ? "벽 충돌 켜짐: 가디언 경계(없으면 가상 방 벽)와 천장에 부딪혀요."
                : "벽 충돌을 껐어요. 바닥만 남아요.";
        }

        public string ToggleHands()
        {
            HandsEnabled = !HandsEnabled;
            StateChanged?.Invoke();
            return HandsEnabled
                ? "손/컨트롤러 밀기·집기 켜짐. 그립 또는 핀치로 집어요."
                : "손/컨트롤러 상호작용을 껐어요.";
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
            int added = 0;
            var strokes = new List<Stroke>();
            var widgets = new List<GrabWidget>();
            if (dropAll)
            {
                if (SketchMemoryScript.m_Instance != null)
                {
                    strokes.AddRange(SketchMemoryScript.m_Instance.GetMemoryList);
                }
                foreach (var widget in FindObjectsOfType<GrabWidget>())
                {
                    if (IsPhysicsWidget(widget))
                    {
                        widgets.Add(widget);
                    }
                }
            }
            else if (SelectionManager.m_Instance != null)
            {
                strokes.AddRange(SelectionManager.m_Instance.SelectedStrokes);
                widgets.AddRange(SelectionManager.m_Instance.SelectedWidgets);
            }

            foreach (var stroke in strokes)
            {
                if (m_Bodies.Count >= kMaxBodies) break;
                if (TryAddStrokeBody(stroke)) added++;
            }
            foreach (var widget in widgets)
            {
                if (m_Bodies.Count >= kMaxBodies) break;
                if (TryAddWidgetBody(widget)) added++;
            }
            return added;
        }

        private static bool IsPhysicsWidget(GrabWidget widget)
        {
            if (widget == null || widget.Pinned || !widget.IsAvailable())
            {
                return false;
            }
            // Panels, stencils, selection/symmetry helpers stay put.
            return widget is ModelWidget || widget is ImageWidget ||
                   widget is VideoWidget || widget is TextWidget ||
                   widget is LightWidget || widget is SoundClipWidget;
        }

        private bool TryAddStrokeBody(Stroke stroke)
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
            };
            body.StartCenterScene = body.CenterScene;

            // Sample spheres along the stroke so long strokes rest and
            // stack along their length instead of on one big sphere.
            int count = Mathf.Min(kMaxSubSpheres, points.Length);
            float spacing = 0f;
            if (points.Length > 1)
            {
                float length = 0f;
                for (int i = 1; i < points.Length; i++)
                {
                    length += Vector3.Distance(points[i].m_Pos, points[i - 1].m_Pos);
                }
                spacing = length / Mathf.Max(1, count - 1) * scale;
            }
            float sphereRadius = Mathf.Clamp(spacing * 0.55f, 0.03f, 0.30f);
            float volume = 0f;
            for (int s = 0; s < count; s++)
            {
                int index = count == 1
                    ? 0
                    : Mathf.RoundToInt(s * (points.Length - 1f) / (count - 1f));
                Vector3 scenePoint = canvasPose * points[index].m_Pos;
                body.Spheres.Add(new SubSphere
                {
                    Offset = scenePoint - body.CenterScene,
                    Radius = sphereRadius,
                });
                volume += sphereRadius * sphereRadius * sphereRadius;
            }
            FinishBody(body, volume);
            m_Bodies.Add(body);
            m_BodyStrokes.Add(stroke);
            return true;
        }

        private bool TryAddWidgetBody(GrabWidget widget)
        {
            if (widget == null || m_BodyWidgets.Contains(widget) || widget.Pinned)
            {
                return false;
            }
            var canvas = widget.Canvas;
            if (canvas == null)
            {
                return false;
            }
            Bounds bounds = widget.GetBounds(); // canvas space
            if (bounds.size.sqrMagnitude < 1e-8f)
            {
                bounds = new Bounds(widget.LocalTransform.translation,
                    Vector3.one * 0.2f);
            }
            TrTransform canvasPose = canvas.LocalPose;
            float scale = Mathf.Max(Mathf.Abs(canvasPose.scale), 0.001f);
            var body = new Body
            {
                Widget = widget,
                Canvas = canvas,
                CanvasPose = canvasPose,
                WidgetStartLocal = widget.LocalTransform,
                CenterScene = canvasPose * bounds.center,
            };
            body.StartCenterScene = body.CenterScene;

            // Three spheres along the longest axis (one if roughly round).
            Vector3 extents = bounds.extents * scale;
            int axis = extents.x >= extents.y && extents.x >= extents.z ? 0
                : (extents.y >= extents.z ? 1 : 2);
            float along = extents[axis];
            float cross = Mathf.Max(0.03f,
                Mathf.Min(extents[(axis + 1) % 3], extents[(axis + 2) % 3]));
            float sphereRadius = Mathf.Clamp(
                Mathf.Max(cross, along * 0.45f), 0.03f, 0.6f);
            int count = along > cross * 1.6f ? 3 : 1;
            float volume = 0f;
            for (int s = 0; s < count; s++)
            {
                float t = count == 1 ? 0f : (s / (count - 1f) - 0.5f) * 1.2f;
                Vector3 offset = Vector3.zero;
                offset[axis] = along * t;
                // Bounds axes are canvas axes; rotate into scene frame.
                offset = canvasPose.rotation * offset;
                body.Spheres.Add(new SubSphere
                {
                    Offset = offset,
                    Radius = sphereRadius,
                });
                volume += sphereRadius * sphereRadius * sphereRadius;
            }
            FinishBody(body, volume);
            m_Bodies.Add(body);
            m_BodyWidgets.Add(widget);
            return true;
        }

        private static void FinishBody(Body body, float volume)
        {
            float radius = 0.02f;
            foreach (var sphere in body.Spheres)
            {
                radius = Mathf.Max(radius, sphere.Offset.magnitude + sphere.Radius);
            }
            body.Radius = Mathf.Clamp(radius, 0.02f, 3f);
            body.BaseMass = Mathf.Clamp(0.2f + volume * 30f, 0.1f, 50f);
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
            if (WallsEnabled)
            {
                m_BoundaryTimer -= Time.deltaTime;
                if (m_BoundaryTimer <= 0f)
                {
                    m_BoundaryTimer = 2f;
                    RefreshWalls();
                }
            }

            float dt = Mathf.Min(Time.deltaTime, 1f / 30f);
            if (dt <= 0f)
            {
                return;
            }
            UpdateInteractors(dt);
            const int kSubsteps = 2;
            float step = dt / kSubsteps;
            for (int s = 0; s < kSubsteps; s++)
            {
                StepPhysics(step);
            }
            foreach (var body in m_Bodies)
            {
                if (!body.Sleeping && body.Alive)
                {
                    ApplyBody(body);
                }
            }
        }

        private Vector3 SphereCenter(Body body, SubSphere sphere)
        {
            return body.CenterScene + body.Rotation * sphere.Offset;
        }

        private void StepPhysics(float dt)
        {
            float dragFactor = Mathf.Exp(-AirDrag * dt);
            foreach (var body in m_Bodies)
            {
                body.Supported = false;
                if (!body.Alive || body.Sleeping)
                {
                    continue;
                }
                if (body.GrabbedBy >= 0)
                {
                    var interactor = m_Interactors[body.GrabbedBy];
                    Vector3 target = interactor.PosScene + body.GrabOffset;
                    Vector3 toTarget = target - body.CenterScene;
                    body.Velocity = Vector3.ClampMagnitude(toTarget / dt, 6f);
                    body.CenterScene += body.Velocity * dt;
                    body.AngularVelocity *= 0.8f;
                }
                else
                {
                    body.Velocity += Vector3.down * (Gravity * dt);
                    body.Velocity *= dragFactor;
                    body.AngularVelocity *= Mathf.Exp(-(0.1f + AirDrag) * dt);
                    body.CenterScene += body.Velocity * dt;
                }
                float angSpeed = body.AngularVelocity.magnitude;
                if (angSpeed > 0.001f)
                {
                    var delta = Quaternion.AngleAxis(
                        angSpeed * dt * Mathf.Rad2Deg,
                        body.AngularVelocity / angSpeed);
                    body.Rotation = delta * body.Rotation;
                }
                CollidePlanes(body);
            }

            CollideBodies();
            if (HandsEnabled)
            {
                CollideInteractors();
            }

            // Sleep when slow and supported, so piles settle.
            foreach (var body in m_Bodies)
            {
                if (body.Sleeping || body.GrabbedBy >= 0)
                {
                    continue;
                }
                bool still = body.Velocity.sqrMagnitude < kSleepSpeed * kSleepSpeed &&
                             body.AngularVelocity.sqrMagnitude < 0.04f;
                if (still && (body.Supported || Mathf.Abs(Gravity) < 0.01f))
                {
                    body.StillTime += dt;
                    if (body.StillTime >= kSleepDelay)
                    {
                        body.Sleeping = true;
                        body.Velocity = Vector3.zero;
                        body.AngularVelocity = Vector3.zero;
                        if (body.Alive)
                        {
                            ApplyBody(body);
                        }
                    }
                }
                else
                {
                    body.StillTime = 0f;
                }
            }
        }

        private void CollidePlanes(Body body)
        {
            foreach (var sphere in body.Spheres)
            {
                Vector3 center = SphereCenter(body, sphere);
                // Floor.
                float floorY = FloorHeight + sphere.Radius;
                if (center.y < floorY)
                {
                    body.CenterScene.y += floorY - center.y;
                    center.y = floorY;
                    if (Gravity >= 0f) body.Supported = true;
                    ApplyContact(body, center, Vector3.up);
                }
                if (WallsEnabled)
                {
                    // Ceiling (matters for reverse gravity).
                    float ceilingY = FloorHeight + kCeilingHeight - sphere.Radius;
                    if (center.y > ceilingY)
                    {
                        body.CenterScene.y -= center.y - ceilingY;
                        center.y = ceilingY;
                        if (Gravity < 0f) body.Supported = true;
                        ApplyContact(body, center, Vector3.down);
                    }
                    CollideWalls(body, sphere, center);
                }
            }
        }

        /// Velocity response for a static plane contact.
        private void ApplyContact(Body body, Vector3 contact, Vector3 normal)
        {
            float velAlongNormal = Vector3.Dot(body.Velocity, normal);
            if (velAlongNormal < 0f)
            {
                float bounce = -velAlongNormal * Restitution;
                body.Velocity += normal * (-velAlongNormal +
                    (bounce > 0.15f ? bounce : 0f));
            }
            // Friction: bleed tangential velocity and spin.
            Vector3 tangentVel = body.Velocity -
                normal * Vector3.Dot(body.Velocity, normal);
            body.Velocity -= tangentVel * Friction * 0.5f;
            body.AngularVelocity *= 1f - Friction * 0.5f;
            // Rolling torque from tangential motion.
            Vector3 offset = contact - body.CenterScene;
            body.AngularVelocity += Vector3.Cross(offset, tangentVel) *
                (Friction * SpinScale / Mathf.Max(0.05f, body.Radius * body.Radius)) *
                0.02f;
        }

        private void CollideWalls(Body body, SubSphere sphere, Vector3 center)
        {
            if (m_WallPointsScene.Count < 2)
            {
                return;
            }
            Vector3 centroid = Vector3.zero;
            foreach (var point in m_WallPointsScene)
            {
                centroid += point;
            }
            centroid /= m_WallPointsScene.Count;

            for (int i = 0; i < m_WallPointsScene.Count; i++)
            {
                Vector3 a = m_WallPointsScene[i];
                Vector3 b = m_WallPointsScene[(i + 1) % m_WallPointsScene.Count];
                Vector3 ab = b - a;
                ab.y = 0f;
                float lenSq = ab.sqrMagnitude;
                if (lenSq < 1e-6f)
                {
                    continue;
                }
                Vector3 ap = center - a;
                ap.y = 0f;
                float t = Mathf.Clamp01(Vector3.Dot(ap, ab) / lenSq);
                Vector3 closest = a + ab * t;
                Vector3 inward = new Vector3(-ab.z, 0f, ab.x).normalized;
                if (Vector3.Dot(centroid - closest, inward) < 0f)
                {
                    inward = -inward;
                }
                Vector3 toCenter = center - closest;
                toCenter.y = 0f;
                float signedDist = Vector3.Dot(toCenter, inward);
                if (signedDist < sphere.Radius)
                {
                    body.CenterScene += inward * (sphere.Radius - signedDist);
                    center += inward * (sphere.Radius - signedDist);
                    ApplyContact(body, center - inward * sphere.Radius, inward);
                }
            }
        }

        private void CollideBodies()
        {
            for (int i = 0; i < m_Bodies.Count; i++)
            {
                var a = m_Bodies[i];
                if (!a.Alive)
                {
                    continue;
                }
                for (int j = i + 1; j < m_Bodies.Count; j++)
                {
                    var b = m_Bodies[j];
                    if (!b.Alive || (a.Sleeping && b.Sleeping))
                    {
                        continue;
                    }
                    float broadDist = a.Radius + b.Radius;
                    if ((b.CenterScene - a.CenterScene).sqrMagnitude >
                        broadDist * broadDist)
                    {
                        continue;
                    }
                    foreach (var sphereA in a.Spheres)
                    {
                        Vector3 centerA = SphereCenter(a, sphereA);
                        foreach (var sphereB in b.Spheres)
                        {
                            Vector3 centerB = SphereCenter(b, sphereB);
                            ResolveSpherePair(a, centerA, sphereA.Radius,
                                b, centerB, sphereB.Radius);
                        }
                    }
                }
            }
        }

        private void ResolveSpherePair(Body a, Vector3 centerA, float radiusA,
            Body b, Vector3 centerB, float radiusB)
        {
            Vector3 delta = centerB - centerA;
            float minDist = radiusA + radiusB;
            float distSq = delta.sqrMagnitude;
            if (distSq >= minDist * minDist || distSq < 1e-8f)
            {
                return;
            }
            float dist = Mathf.Sqrt(distSq);
            Vector3 normal = delta / dist;
            float penetration = minDist - dist;

            float invMassA = a.Sleeping || a.GrabbedBy >= 0
                ? 0f : 1f / a.Mass(MassScale);
            float invMassB = b.Sleeping || b.GrabbedBy >= 0
                ? 0f : 1f / b.Mass(MassScale);
            float invMassSum = invMassA + invMassB;
            if (invMassSum <= 0f)
            {
                return;
            }
            a.CenterScene -= normal * (penetration * invMassA / invMassSum);
            b.CenterScene += normal * (penetration * invMassB / invMassSum);

            if (Gravity >= 0f)
            {
                if (normal.y > 0.5f) b.Supported = true;
                else if (normal.y < -0.5f) a.Supported = true;
            }
            else
            {
                if (normal.y < -0.5f) b.Supported = true;
                else if (normal.y > 0.5f) a.Supported = true;
            }

            Vector3 relVel = b.Velocity - a.Velocity;
            float velAlongNormal = Vector3.Dot(relVel, normal);
            if (velAlongNormal < 0f)
            {
                float impulseMag = -(1f + Restitution) * velAlongNormal /
                    invMassSum;
                Vector3 impulse = normal * impulseMag;
                a.Velocity -= impulse * invMassA;
                b.Velocity += impulse * invMassB;

                // Friction impulse along the tangent.
                Vector3 tangent = relVel - normal * velAlongNormal;
                if (tangent.sqrMagnitude > 1e-6f)
                {
                    Vector3 frictionImpulse = -tangent.normalized *
                        Mathf.Min(tangent.magnitude / invMassSum,
                            impulseMag * Friction);
                    a.Velocity -= frictionImpulse * invMassA;
                    b.Velocity += frictionImpulse * invMassB;
                }

                // Spin from off-centre contact.
                Vector3 contact = centerA + normal * radiusA;
                if (invMassA > 0f)
                {
                    a.AngularVelocity += Vector3.Cross(
                        contact - a.CenterScene, -impulse) * invMassA *
                        SpinScale / Mathf.Max(0.02f, a.Radius * a.Radius) * 0.1f;
                }
                if (invMassB > 0f)
                {
                    b.AngularVelocity += Vector3.Cross(
                        contact - b.CenterScene, impulse) * invMassB *
                        SpinScale / Mathf.Max(0.02f, b.Radius * b.Radius) * 0.1f;
                }
            }

            if (a.Sleeping && b.Velocity.sqrMagnitude > 0.25f) a.Sleeping = false;
            if (b.Sleeping && a.Velocity.sqrMagnitude > 0.25f) b.Sleeping = false;
        }

        // ---- Interactors (controllers + hands) ----

        private Transform SceneParent()
        {
            var mainCanvas = App.Scene != null ? App.Scene.MainCanvas : null;
            return mainCanvas != null ? mainCanvas.transform.parent : null;
        }

        private Vector3 GlobalToScene(Vector3 global)
        {
            var parent = SceneParent();
            return parent != null ? parent.InverseTransformPoint(global) : global;
        }

        private Vector3 GlobalDirToScene(Vector3 globalDir)
        {
            var parent = SceneParent();
            return parent != null
                ? parent.InverseTransformDirection(globalDir)
                : globalDir;
        }

        private void UpdateInteractors(float dt)
        {
            // Controllers (the hand bridge routes tracked hands into these
            // too, so pinch-drawn hands also push through here; the raw
            // hand interactors below add palm pushing on top).
            UpdateControllerInteractor(0, InputManager.ControllerName.Wand);
            UpdateControllerInteractor(1, InputManager.ControllerName.Brush);
            UpdateHandInteractors();

            for (int i = 0; i < m_Interactors.Length; i++)
            {
                var interactor = m_Interactors[i];
                if (interactor.Active && interactor.HasPrev && dt > 0f)
                {
                    Vector3 velocity =
                        (interactor.PosScene - interactor.PrevPosScene) / dt;
                    interactor.VelocityScene = Vector3.Lerp(
                        interactor.VelocityScene,
                        Vector3.ClampMagnitude(velocity, 8f), 0.5f);
                }
                else
                {
                    interactor.VelocityScene = Vector3.zero;
                }
                interactor.PrevPosScene = interactor.PosScene;
                interactor.HasPrev = interactor.Active;

                // Grab start / release (throw).
                if (HandsEnabled && interactor.Active &&
                    interactor.GrabHeld && !interactor.GrabWasHeld)
                {
                    TryGrab(i, interactor);
                }
                if (!interactor.GrabHeld || !interactor.Active)
                {
                    ReleaseGrab(i, interactor);
                }
                interactor.GrabWasHeld = interactor.GrabHeld;
            }
        }

        private void UpdateControllerInteractor(int index,
            InputManager.ControllerName name)
        {
            var interactor = m_Interactors[index];
            interactor.Active = false;
            interactor.GrabHeld = false;
            if (InputManager.m_Instance == null)
            {
                return;
            }
            var info = InputManager.Controllers[(int)name];
            if (info == null || !info.IsTrackedObjectValid)
            {
                return;
            }
            // When this side is routed to a tracked hand, the hand
            // interactor handles it (avoids double pushing).
            bool isBrush = name == InputManager.ControllerName.Brush;
            if (AndroidXRHandBridge.UseHand(isBrush))
            {
                return;
            }
            interactor.Active = true;
            interactor.PosScene = GlobalToScene(info.m_Position);
            interactor.GrabHeld = info.GetControllerGrip();
        }

        private void UpdateHandInteractors()
        {
            m_Interactors[2].Active = false;
            m_Interactors[3].Active = false;
            m_Interactors[2].GrabHeld = false;
            m_Interactors[3].GrabHeld = false;

            if (m_HandSubsystem == null || !m_HandSubsystem.running)
            {
                m_HandSearchTimer -= Time.deltaTime;
                if (m_HandSearchTimer > 0f)
                {
                    return;
                }
                m_HandSearchTimer = 1f;
                var subsystems = new List<XRHandSubsystem>();
                SubsystemManager.GetSubsystems(subsystems);
                foreach (var subsystem in subsystems)
                {
                    if (subsystem.running)
                    {
                        m_HandSubsystem = subsystem;
                        break;
                    }
                }
                if (m_HandSubsystem == null)
                {
                    return;
                }
            }

            var bridge = AndroidXRHandBridge.Instance;
            Transform origin = bridge != null ? bridge.trackingOrigin : null;
            if (origin == null)
            {
                return;
            }
            UpdateHandInteractor(2, m_HandSubsystem.leftHand, origin);
            UpdateHandInteractor(3, m_HandSubsystem.rightHand, origin);
        }

        private void UpdateHandInteractor(int index, XRHand hand, Transform origin)
        {
            if (!hand.isTracked)
            {
                return;
            }
            var palm = hand.GetJoint(XRHandJointID.Palm);
            if (!palm.TryGetPose(out Pose palmPose))
            {
                return;
            }
            HandTrackingSeen = true;
            var interactor = m_Interactors[index];
            interactor.Active = true;
            interactor.PosScene = GlobalToScene(
                origin.TransformPoint(palmPose.position));

            // Pinch = thumb tip close to index tip.
            var thumb = hand.GetJoint(XRHandJointID.ThumbTip);
            var indexTip = hand.GetJoint(XRHandJointID.IndexTip);
            if (thumb.TryGetPose(out Pose thumbPose) &&
                indexTip.TryGetPose(out Pose indexPose))
            {
                interactor.GrabHeld =
                    Vector3.Distance(thumbPose.position, indexPose.position) < 0.035f;
            }
        }

        private void TryGrab(int index, Interactor interactor)
        {
            Body best = null;
            float bestDist = float.MaxValue;
            foreach (var body in m_Bodies)
            {
                if (!body.Alive || body.GrabbedBy >= 0)
                {
                    continue;
                }
                float dist = Vector3.Distance(interactor.PosScene, body.CenterScene) -
                    body.Radius;
                if (dist < 0.20f && dist < bestDist)
                {
                    best = body;
                    bestDist = dist;
                }
            }
            if (best != null)
            {
                best.GrabbedBy = index;
                best.GrabOffset = best.CenterScene - interactor.PosScene;
                best.Sleeping = false;
                best.StillTime = 0f;
            }
        }

        private void ReleaseGrab(int index, Interactor interactor)
        {
            foreach (var body in m_Bodies)
            {
                if (body.GrabbedBy == index)
                {
                    body.GrabbedBy = -1;
                    // Throw with the hand/controller velocity.
                    body.Velocity = interactor.VelocityScene * 1.15f;
                    body.Sleeping = false;
                }
            }
        }

        private void CollideInteractors()
        {
            for (int i = 0; i < m_Interactors.Length; i++)
            {
                var interactor = m_Interactors[i];
                if (!interactor.Active)
                {
                    continue;
                }
                foreach (var body in m_Bodies)
                {
                    if (!body.Alive || body.GrabbedBy == i)
                    {
                        continue;
                    }
                    float broadDist = body.Radius + kInteractorRadius + 0.05f;
                    if ((body.CenterScene - interactor.PosScene).sqrMagnitude >
                        broadDist * broadDist)
                    {
                        continue;
                    }
                    foreach (var sphere in body.Spheres)
                    {
                        Vector3 center = SphereCenter(body, sphere);
                        Vector3 delta = center - interactor.PosScene;
                        float minDist = sphere.Radius + kInteractorRadius;
                        float distSq = delta.sqrMagnitude;
                        if (distSq >= minDist * minDist || distSq < 1e-8f)
                        {
                            continue;
                        }
                        float dist = Mathf.Sqrt(distSq);
                        Vector3 normal = delta / dist;
                        body.Sleeping = false;
                        body.StillTime = 0f;
                        body.CenterScene += normal * (minDist - dist);
                        // Transfer hand velocity along the normal (push),
                        // plus a little tangential drag so swipes carry.
                        float handAlongNormal =
                            Vector3.Dot(interactor.VelocityScene, normal);
                        float bodyAlongNormal =
                            Vector3.Dot(body.Velocity, normal);
                        if (handAlongNormal > bodyAlongNormal)
                        {
                            body.Velocity += normal *
                                (handAlongNormal - bodyAlongNormal) *
                                (1f + Restitution * 0.5f);
                        }
                        body.Velocity += interactor.VelocityScene * 0.05f;
                        Vector3 contact = center - normal * sphere.Radius;
                        body.AngularVelocity += Vector3.Cross(
                            contact - body.CenterScene,
                            interactor.VelocityScene) * SpinScale * 0.15f /
                            Mathf.Max(0.05f, body.Radius);
                    }
                }
            }
        }

        // ---- Room walls (guardian boundary or manual box) ----

        private void RefreshWalls()
        {
            m_WallPointsScene.Clear();
            var bridge = AndroidXRHandBridge.Instance;
            Transform origin = bridge != null ? bridge.trackingOrigin : null;
            if (origin != null)
            {
                var subsystems = new List<XRInputSubsystem>();
                SubsystemManager.GetSubsystems(subsystems);
                var points = new List<Vector3>();
                foreach (var subsystem in subsystems)
                {
                    if (subsystem.running &&
                        subsystem.TryGetBoundaryPoints(points) &&
                        points.Count >= 3)
                    {
                        foreach (var point in points)
                        {
                            m_WallPointsScene.Add(GlobalToScene(
                                origin.TransformPoint(point)));
                        }
                        break;
                    }
                }
            }
            if (m_WallPointsScene.Count < 3)
            {
                // Manual room box around the scene origin.
                float h = kManualRoomHalfExtent;
                m_WallPointsScene.Clear();
                m_WallPointsScene.Add(new Vector3(-h, 0f, -h));
                m_WallPointsScene.Add(new Vector3(h, 0f, -h));
                m_WallPointsScene.Add(new Vector3(h, 0f, h));
                m_WallPointsScene.Add(new Vector3(-h, 0f, h));
            }
        }

        // ---- Applying transforms ----

        private TrTransform DesiredCanvasTransform(Body body)
        {
            var scene = TrTransform.T(body.CenterScene) *
                        TrTransform.R(body.Rotation) *
                        TrTransform.T(-body.StartCenterScene);
            return body.CanvasPose.inverse * scene * body.CanvasPose;
        }

        private void ApplyBody(Body body)
        {
            if (body.Stroke != null)
            {
                ApplyBodyTransform(body, DesiredCanvasTransform(body));
            }
            else if (body.Widget != null)
            {
                body.Widget.LocalTransform =
                    DesiredCanvasTransform(body) * body.WidgetStartLocal;
            }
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
                    material.SetFloat("_Surface", 1f);
                    material.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                    material.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                    material.SetInt("_ZWrite", 0);
                    material.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
                    renderer.material = material;
                }
                renderer.shadowCastingMode =
                    UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                var parent = SceneParent();
                if (parent != null)
                {
                    m_FloorVisual.transform.SetParent(parent, worldPositionStays: false);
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
