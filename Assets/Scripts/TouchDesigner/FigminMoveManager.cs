// Figmin XR-style remote object move + motion editor (opt-in,
// default OFF).
//
// The move unit is the current selection as a whole: strokes the
// user grouped (SketchGroupTag) are selected together, and every
// selected stroke/widget lives on the SelectionCanvas, so moving
// SelectionManager.SelectionTransform moves the grouped object as
// one rigid unit no matter how far away it is. Deselecting bakes
// the transform into the strokes (existing SelectionManager path),
// so the move persists in the sketch.
//
// While ON and a selection exists, movement happens ONLY while
// the thumbstick is pushed (figmin2: always-on controller carry
// dragged the selection apart while selecting several objects):
//   - thumbstick up/down: push/pull along the controller's pointing
//     direction (forward/back), speed scaled by distance so far
//     objects travel faster; thumbstick left/right strafes.
//   - while the stick is held, controller translation + rotation
//     also carry the object 1:1 (rotation about the object
//     centre), even at a distance (remote carry).
// Stick neutral or selection tool active = stock selection
// behaviour, zero movement.
//
// Motion editor (Figmin style): select the grouped object, press
// record, move it with stick + controller while position/rotation
// are sampled at 30 Hz, press stop and the recording plays back as
// a loop. Playback speed is adjustable; loop mode is repeat or
// ping-pong (왕복). Stopping playback returns the object to the
// pose where playback started (non-destructive preview); the
// recording itself lives in memory for this session only and is
// NOT saved into the sketch file in this version.
//
// Undo: a movement burst records MoveWidgetCommands on the
// SelectionWidget (same command the grab path uses), merged into
// one undo step, finalized after a short idle.
//
// Audio and particle paths are untouched. While active with a
// selection, brush-size scroll input is suppressed in
// SketchControlsScript so the stick does not resize the brush.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace TiltBrush
{
    public enum FigminPlayMode { Loop = 0, PingPong = 1 }

    public class FigminMoveManager : MonoBehaviour
    {
        private static FigminMoveManager s_Instance;
        public static FigminMoveManager Instance
        {
            get { EnsureInstance(); return s_Instance; }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatic() { s_Instance = null; }

        private static void EnsureInstance()
        {
            if (s_Instance != null) return;
            var go = new GameObject("FigminMoveManager");
            DontDestroyOnLoad(go);
            s_Instance = go.AddComponent<FigminMoveManager>();
        }

        public event Action StateChanged;
        public bool IsOn { get; private set; }
        public float SpeedScale { get; private set; } = 1f;
        public float PlaySpeed { get; private set; } = 1f;
        public FigminPlayMode PlayMode { get; private set; } = FigminPlayMode.Loop;
        public bool IsRecording { get; private set; }
        public bool IsPlaying { get; private set; }
        public bool HasRecording => m_Samples.Count >= 2;
        public float RecordingDuration =>
            m_Samples.Count > 0 ? m_Samples[m_Samples.Count - 1].Time : 0f;
        public string Status { get; private set; } =
            "객체 원격이동 OFF (선택한 묶음 객체를 조이스틱+컨트롤러로 이동)";

        // Live one-line state for the panel, updated every refresh
        // so recording/playback progress is visible at a glance.
        public string LiveStatus
        {
            get
            {
                if (IsRecording)
                    return $"● 녹화 중 {Time.time - m_RecordStartTime:0.0}초 · " +
                        $"{m_Samples.Count}샘플 — ■ 녹화 정지 버튼을 누르세요";
                if (IsPlaying)
                    return $"▶ 루프 재생 중 {RecordingDuration:0.0}초 · " +
                        (PlayMode == FigminPlayMode.Loop ? "반복" : "왕복") +
                        $" · {PlaySpeed:0.00}배속 — ■ 재생 정지로 멈춤";
                return Status;
            }
        }

        // True while the stick should drive the selection instead of
        // brush size. Checked by SketchControlsScript.
        public bool BlocksToolScale =>
            IsOn && SelectionManager.m_Instance != null &&
            SelectionManager.m_Instance.HasSelection;

        private const float kStickDeadzone = 0.15f;
        private const float kBaseSpeed = 1.2f; // m/s at ~1.5 m distance
        private const float kIdleFinalizeSeconds = 0.4f;
        private const float kMoveActivityThreshold = 0.0004f; // m/frame
        private const float kSampleInterval = 1f / 30f;
        private const float kMinRecordingSeconds = 0.3f;

        private struct Sample
        {
            public float Time;
            public Vector3 Translation;
            public Quaternion Rotation;
            public float Scale;
        }

        private readonly List<Sample> m_Samples = new List<Sample>();
        private float m_RecordStartTime;
        private float m_NextSampleTime;
        private float m_PlayTime;
        private TrTransform m_PlayStartPose;

        private bool m_HasPrevControllerPose;
        private Vector3 m_PrevControllerPos;
        private Quaternion m_PrevControllerRot;
        private bool m_SessionActive;
        private float m_LastActivityTime;

        public void Toggle()
        {
            IsOn = !IsOn;
            if (!IsOn)
            {
                StopRecordingInternal(autoPlay: false);
                StopPlaybackInternal(restorePose: true);
                EndSession();
            }
            m_HasPrevControllerPose = false;
            Status = IsOn
                ? "객체 원격이동 ON: 조이스틱을 밀고 있을 때만 이동 (앞뒤=전진/후진, 미는 동안 컨트롤러 이동·회전 추종)"
                : "객체 원격이동 OFF";
            StateChanged?.Invoke();
        }

        public void SetSpeedScale(float v)
        {
            SpeedScale = Mathf.Clamp(v, 0.2f, 3f);
            StateChanged?.Invoke();
        }

        public void SetPlaySpeed(float v)
        {
            PlaySpeed = Mathf.Clamp(v, 0.25f, 3f);
            StateChanged?.Invoke();
        }

        public void TogglePlayMode()
        {
            PlayMode = PlayMode == FigminPlayMode.Loop
                ? FigminPlayMode.PingPong : FigminPlayMode.Loop;
            Status = PlayMode == FigminPlayMode.Loop
                ? "재생 모드: 반복 (처음부터 다시)" : "재생 모드: 왕복 (앞뒤로)";
            StateChanged?.Invoke();
        }

        // Explicit start/stop (separate panel buttons). The old
        // single toggle relabelled itself to "stop", which read as
        // "no stop button" on the headset, and its guard also
        // blocked stopping when the selection was lost. Start
        // auto-enables remote move so the only prerequisite is a
        // selection; stop always works. Stopping auto-starts loop
        // playback, like Figmin's motion editor.
        public void StartRecording()
        {
            if (IsRecording)
            {
                Status = "이미 녹화 중이에요 — ■ 녹화 정지 버튼을 누르세요";
                StateChanged?.Invoke();
                return;
            }
            var sel = SelectionManager.m_Instance;
            if (sel == null || !sel.HasSelection)
            {
                Status = "녹화하려면 먼저 묶음 객체를 선택하세요 (선택 후 ● 녹화 시작)";
                StateChanged?.Invoke();
                return;
            }
            if (!IsOn)
            {
                IsOn = true;
                m_HasPrevControllerPose = false;
            }
            StopPlaybackInternal(restorePose: true);
            m_Samples.Clear();
            m_RecordStartTime = Time.time;
            m_NextSampleTime = 0f;
            IsRecording = true;
            AddSample(sel, 0f);
            Status = "● 녹화 중: 조이스틱을 밀며 객체를 움직이세요. ■ 녹화 정지를 누르면 루프 재생";
            StateChanged?.Invoke();
        }

        public void StopRecording()
        {
            if (!IsRecording)
            {
                Status = HasRecording
                    ? "녹화 중이 아니에요. ▶ 재생으로 녹화를 볼 수 있어요"
                    : "녹화 중이 아니에요. ● 녹화 시작부터 누르세요";
                StateChanged?.Invoke();
                return;
            }
            StopRecordingInternal(autoPlay: true);
            StateChanged?.Invoke();
        }

        public void ToggleRecording()
        {
            if (IsRecording) StopRecording();
            else StartRecording();
        }

        public void TogglePlayback()
        {
            if (IsPlaying)
            {
                StopPlaybackInternal(restorePose: true);
                Status = "재생 정지 (녹화 시작 위치로 복귀)";
            }
            else if (HasRecording)
            {
                var sel = SelectionManager.m_Instance;
                if (sel == null || !sel.HasSelection)
                    Status = "재생하려면 녹화한 객체를 다시 선택하세요";
                else if (!IsOn)
                {
                    IsOn = true;
                    m_HasPrevControllerPose = false;
                    StartPlayback();
                }
                else StartPlayback();
            }
            else
            {
                Status = "녹화가 없어요. ● 녹화 시작부터 누르세요";
            }
            StateChanged?.Invoke();
        }

        public void ClearRecording()
        {
            StopPlaybackInternal(restorePose: true);
            IsRecording = false;
            m_Samples.Clear();
            Status = "녹화 삭제됨";
            StateChanged?.Invoke();
        }

        private void StopRecordingInternal(bool autoPlay)
        {
            if (!IsRecording) return;
            IsRecording = false;
            var sel = SelectionManager.m_Instance;
            if (sel != null && sel.HasSelection)
                AddSample(sel, Time.time - m_RecordStartTime);
            if (RecordingDuration < kMinRecordingSeconds)
            {
                m_Samples.Clear();
                Status = "녹화가 너무 짧아 버렸어요 (0.3초 이상 움직여 주세요)";
                return;
            }
            Status = $"녹화 완료 {RecordingDuration:0.0}초 · {m_Samples.Count}샘플";
            if (autoPlay)
            {
                if (sel != null && sel.HasSelection) StartPlayback();
                else Status += " — 객체를 다시 선택하고 ▶ 재생을 누르세요";
            }
        }

        private void StartPlayback()
        {
            var sel = SelectionManager.m_Instance;
            if (!HasRecording)
            {
                Status = "녹화가 없어요. ● 녹화 시작부터 누르세요";
                return;
            }
            if (sel == null || !sel.HasSelection)
            {
                Status = "재생하려면 녹화한 객체를 다시 선택하세요";
                return;
            }
            EndSession();
            m_PlayStartPose = sel.SelectionTransform;
            m_PlayTime = 0f;
            IsPlaying = true;
            Status = $"▶ 루프 재생 중 {RecordingDuration:0.0}초 · " +
                (PlayMode == FigminPlayMode.Loop ? "반복" : "왕복") +
                $" · {PlaySpeed:0.00}배속";
        }

        private void StopPlaybackInternal(bool restorePose)
        {
            if (!IsPlaying) return;
            IsPlaying = false;
            var sel = SelectionManager.m_Instance;
            if (restorePose && sel != null && sel.HasSelection)
            {
                sel.SelectionTransform = m_PlayStartPose;
                SyncWidget(sel);
            }
        }

        private void AddSample(SelectionManager sel, float t)
        {
            TrTransform xf = sel.SelectionTransform;
            m_Samples.Add(new Sample
            {
                Time = t,
                Translation = xf.translation,
                Rotation = xf.rotation,
                Scale = xf.scale,
            });
        }

        private void Update()
        {
            if (!IsOn) return;
            var sel = SelectionManager.m_Instance;
            if (sel == null || !sel.HasSelection ||
                InputManager.m_Instance == null)
            {
                // Selection lost mid-record: finalize and KEEP the
                // recording (reselect + play), never silently drop.
                if (IsRecording)
                {
                    StopRecordingInternal(autoPlay: false);
                    if (HasRecording)
                        Status += " — 선택이 풀려 녹화를 마쳤어요. 객체 다시 선택 후 ▶ 재생";
                    StateChanged?.Invoke();
                }
                StopPlaybackInternal(restorePose: false);
                EndSession();
                m_HasPrevControllerPose = false;
                return;
            }

            // Sample first, before any controller-tracking / UI
            // early-outs, so a recording always gets its 30 Hz
            // keyframes even while aiming at the panel.
            SampleIfRecording(sel);

            if (IsPlaying)
            {
                UpdatePlayback(sel);
                // Keep controller reference fresh for after playback.
                var b = InputManager.Brush;
                if (b != null && b.Transform != null)
                {
                    m_PrevControllerPos = b.Transform.position;
                    m_PrevControllerRot = b.Transform.rotation;
                    m_HasPrevControllerPose = true;
                }
                return;
            }

            var brush = InputManager.Brush;
            if (brush == null || brush.Transform == null ||
                !brush.IsTrackedObjectValid)
            {
                m_HasPrevControllerPose = false;
                return;
            }

            Vector3 controllerPos = brush.Transform.position;
            Quaternion controllerRot = brush.Transform.rotation;
            if (!m_HasPrevControllerPose)
            {
                m_PrevControllerPos = controllerPos;
                m_PrevControllerRot = controllerRot;
                m_HasPrevControllerPose = true;
                return;
            }
            Vector3 controllerDelta = controllerPos - m_PrevControllerPos;
            Quaternion controllerRotDelta =
                controllerRot * Quaternion.Inverse(m_PrevControllerRot);
            m_PrevControllerPos = controllerPos;
            m_PrevControllerRot = controllerRot;

            // Do not fight UI interaction or an active selection grab:
            // keep the reference pose fresh so resuming has no jump.
            var controls = SketchControlsScript.m_Instance;
            if (controls != null &&
                (controls.IsUserInteractingWithUI() ||
                 controls.IsUserInteractingWithSelectionWidget()))
            {
                SampleIfRecording(sel);
                return;
            }

            Vector2 stick = brush.GetThumbStickValue();
            if (stick.magnitude < kStickDeadzone) stick = Vector2.zero;
            else stick = stick.normalized *
                ((stick.magnitude - kStickDeadzone) / (1f - kStickDeadzone));

            // Movement ONLY while the thumbstick is pushed, and
            // never while the selection tool is active. figmin1
            // applied controller translation/rotation every frame,
            // so moving the hand to select several objects dragged
            // and rotated the growing selection apart. With the
            // stick neutral (or while selecting) selection behaves
            // exactly as stock; the reference pose above stays
            // fresh so engaging the stick never jumps.
            bool selecting = sel.SelectionToolIsHot ||
                (SketchSurfacePanel.m_Instance != null &&
                 SketchSurfacePanel.m_Instance.ActiveToolType ==
                     BaseTool.ToolType.SelectionTool);
            if (stick == Vector2.zero || selecting)
            {
                if (m_SessionActive && !IsRecording &&
                    Time.time - m_LastActivityTime > kIdleFinalizeSeconds)
                {
                    EndSession();
                }
                return;
            }

            Transform attach = brush.Geometry != null
                ? brush.Geometry.ToolAttachPoint : brush.Transform;

            var widget = sel.SelectionWidgetInstance;
            Vector3 centre = widget != null
                ? widget.transform.position
                : App.Scene.SelectionCanvas.Pose.translation;
            float dist = Vector3.Distance(controllerPos, centre);
            float distFactor = Mathf.Clamp(dist, 0.7f, 3.5f) / 1.5f;
            Vector3 stickDelta = (attach.forward * stick.y + attach.right * stick.x) *
                (kBaseSpeed * SpeedScale * distFactor * Time.deltaTime);

            Vector3 worldDelta = controllerDelta + stickDelta;
            float rotAngle = Quaternion.Angle(Quaternion.identity, controllerRotDelta);
            bool active = stick != Vector2.zero ||
                controllerDelta.magnitude > kMoveActivityThreshold ||
                rotAngle > 0.05f;
            if (active) m_LastActivityTime = Time.time;

            if (worldDelta.sqrMagnitude > 0f || rotAngle > 0.01f)
            {
                if (!m_SessionActive) BeginSession(sel);
                ApplyWorldDelta(sel, worldDelta, controllerRotDelta, centre);
                RecordMove(sel, final: false);
            }

            SampleIfRecording(sel);

            if (m_SessionActive && !IsRecording &&
                Time.time - m_LastActivityTime > kIdleFinalizeSeconds)
            {
                EndSession();
            }
        }

        private void SampleIfRecording(SelectionManager sel)
        {
            if (!IsRecording) return;
            float t = Time.time - m_RecordStartTime;
            if (t >= m_NextSampleTime)
            {
                AddSample(sel, t);
                m_NextSampleTime = t + kSampleInterval;
            }
        }

        private void UpdatePlayback(SelectionManager sel)
        {
            float duration = RecordingDuration;
            if (duration <= 0f) { StopPlaybackInternal(restorePose: true); return; }
            m_PlayTime += Time.deltaTime * PlaySpeed;
            float t;
            if (PlayMode == FigminPlayMode.Loop)
            {
                t = Mathf.Repeat(m_PlayTime, duration);
            }
            else
            {
                float cycle = Mathf.Repeat(m_PlayTime, duration * 2f);
                t = cycle <= duration ? cycle : duration * 2f - cycle;
            }
            // Find bracketing samples (recordings are short; linear
            // scan from the end is fine and handles ping-pong).
            int i = m_Samples.Count - 2;
            while (i > 0 && m_Samples[i].Time > t) i--;
            Sample a = m_Samples[i];
            Sample b = m_Samples[i + 1];
            float span = Mathf.Max(b.Time - a.Time, 1e-4f);
            float f = Mathf.Clamp01((t - a.Time) / span);
            TrTransform xf = sel.SelectionTransform;
            xf.translation = Vector3.Lerp(a.Translation, b.Translation, f);
            xf.rotation = Quaternion.Slerp(a.Rotation, b.Rotation, f);
            xf.scale = Mathf.Lerp(a.Scale, b.Scale, f);
            sel.SelectionTransform = xf;
            SyncWidget(sel);
        }

        private void ApplyWorldDelta(SelectionManager sel, Vector3 worldDelta,
            Quaternion worldRotDelta, Vector3 centre)
        {
            // SelectionTransform is relative to the active canvas pose:
            // a translation change dt there moves the selection by
            // canvasRotation * (canvasScale * dt) in world space.
            TrTransform canvasPose = App.ActiveCanvas.Pose;
            Quaternion invCanvasRot = Quaternion.Inverse(canvasPose.rotation);
            TrTransform xf = sel.SelectionTransform;

            // Rotate about the object centre, then translate: the
            // selection origin orbits the centre by the same delta.
            Vector3 origin = App.Scene.SelectionCanvas.Pose.translation;
            Vector3 newOrigin = centre + worldDelta +
                worldRotDelta * (origin - centre);
            Vector3 canvasDelta = invCanvasRot * (newOrigin - origin) /
                Mathf.Max(canvasPose.scale, 1e-4f);
            xf.translation += canvasDelta;
            xf.rotation = (invCanvasRot * worldRotDelta * canvasPose.rotation) *
                xf.rotation;
            sel.SelectionTransform = xf;
            SyncWidget(sel);
        }

        private void SyncWidget(SelectionManager sel)
        {
            // Keep the selection box glued to the moved object without
            // recomputing bounds every frame.
            var widget = sel.SelectionWidgetInstance;
            if (widget != null)
            {
                widget.SelectionTransform =
                    sel.SelectionTransformToScene(sel.SelectionTransform);
            }
        }

        private void BeginSession(SelectionManager sel)
        {
            m_SessionActive = true;
            m_LastActivityTime = Time.time;
            // Record the pre-move state; later commands merge into
            // this one and update the end state.
            RecordMove(sel, final: false);
        }

        private void EndSession()
        {
            if (!m_SessionActive) return;
            m_SessionActive = false;
            var sel = SelectionManager.m_Instance;
            if (sel != null && sel.HasSelection)
            {
                RecordMove(sel, final: true);
            }
        }

        private void RecordMove(SelectionManager sel, bool final)
        {
            var widget = sel.SelectionWidgetInstance;
            if (widget == null || SketchMemoryScript.m_Instance == null) return;
            SketchMemoryScript.m_Instance.PerformAndRecordCommand(
                new MoveWidgetCommand(widget, widget.LocalTransform,
                    widget.CustomDimension, final: final));
        }
    }
}
