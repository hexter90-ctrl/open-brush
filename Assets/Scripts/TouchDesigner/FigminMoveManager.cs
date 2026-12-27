// Figmin XR-style remote object move + motion editor (opt-in,
// default OFF).
//
// Move unit: the current selection as a whole (grouped strokes
// selected together live on the SelectionCanvas, so moving
// SelectionManager.SelectionTransform moves the grouped object as
// one rigid unit; deselecting bakes it into the strokes).
//
// Movement happens ONLY while the thumbstick is pushed, and never
// while the selection tool is active (figmin1 applied controller
// carry every frame, so selecting several objects dragged the
// growing selection apart). Stick neutral = stock behaviour.
// While the stick is held: stick push/pull/strafe plus controller
// translation/rotation carry, even at a distance.
//
// Motion editor, per layer (figmin2): recordings are stored per
// layer, so layer 1 and layer 2 (etc.) each have their own path
// and ALL layers play back simultaneously, each looping its own
// duration (repeat or ping-pong, shared speed). Record target:
//   - a selection exists  -> the grouped object (selection slot)
//   - no selection        -> the active layer (that layer's slot);
//     while recording, stick-held movement moves the layer canvas
//     pose itself, sampled at 30 Hz.
// Stopping auto-plays everything. Playback is a non-destructive
// preview: stopping restores each layer/object to its pose at
// playback start. Recordings live in memory for this session only
// and are NOT saved into the sketch file in this version. Layer
// pose changes during recording are not in the undo stack.
//
// Audio and particle paths are untouched. While active with a
// selection (or recording a layer), brush-size scroll input is
// suppressed in SketchControlsScript so the stick drives motion.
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
        public bool HasRecording =>
            m_Samples.Count >= 2 || AnyLayerRecording();
        public string Status { get; private set; } =
            "객체 원격이동 OFF (선택 객체 이동 / 선택 없으면 활성 레이어 녹화)";

        // Live one-line state for the panel, refreshed every 0.5 s
        // so recording/playback progress is visible at a glance.
        public string LiveStatus
        {
            get
            {
                if (IsRecording)
                    return $"● 녹화 중 [{RecordTargetLabel}] " +
                        $"{Time.time - m_RecordStartTime:0.0}초 · " +
                        $"{CurrentSamples.Count}샘플 — ■ 녹화 정지 버튼을 누르세요";
                if (IsPlaying)
                    return $"▶ 전체 재생 중 [{PlayingSummary()}] · " +
                        (PlayMode == FigminPlayMode.Loop ? "반복" : "왕복") +
                        $" · {PlaySpeed:0.00}배속 — ■ 재생 정지로 멈춤";
                return Status;
            }
        }

        // True while the stick should drive motion instead of
        // brush size. Checked by SketchControlsScript.
        public bool BlocksToolScale =>
            IsOn && ((SelectionManager.m_Instance != null &&
                      SelectionManager.m_Instance.HasSelection) ||
                     (IsRecording && m_RecordTarget == RecordTarget.Layer));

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

        private enum RecordTarget { None, Selection, Layer }

        private class LayerRecording
        {
            public readonly List<Sample> Samples = new List<Sample>();
            public TrTransform PlayStartPose;
            public float PlayTime;
            public bool Playing;
            public float Duration =>
                Samples.Count > 0 ? Samples[Samples.Count - 1].Time : 0f;
        }

        // Selection-object slot.
        private readonly List<Sample> m_Samples = new List<Sample>();
        private TrTransform m_PlayStartPose;
        private float m_PlayTime;
        private bool m_SelectionPlaying;

        // Per-layer slots, keyed by canvas (survives renames).
        private readonly Dictionary<CanvasScript, LayerRecording>
            m_LayerRecordings = new Dictionary<CanvasScript, LayerRecording>();

        private RecordTarget m_RecordTarget = RecordTarget.None;
        private CanvasScript m_RecordCanvas;
        private float m_RecordStartTime;
        private float m_NextSampleTime;

        private bool m_HasPrevControllerPose;
        private Vector3 m_PrevControllerPos;
        private Quaternion m_PrevControllerRot;
        private bool m_SessionActive;
        private float m_LastActivityTime;

        private List<Sample> CurrentSamples =>
            m_RecordTarget == RecordTarget.Layer && m_RecordCanvas != null
                ? GetLayerRecording(m_RecordCanvas).Samples
                : m_Samples;

        private string RecordTargetLabel =>
            m_RecordTarget == RecordTarget.Layer && m_RecordCanvas != null
                ? LayerLabel(m_RecordCanvas)
                : "선택 객체";

        private static string LayerLabel(CanvasScript canvas)
        {
            // Internal numbering is 0=Main,1,2..; display 1-based
            // so Main is 레이어1, the next 레이어2, matching how
            // the user counts layers.
            int n = App.Scene != null
                ? App.Scene.GetIndexOfCanvas(canvas) + 1 : 1;
            return $"레이어{n}";
        }

        private LayerRecording GetLayerRecording(CanvasScript canvas)
        {
            if (!m_LayerRecordings.TryGetValue(canvas, out var rec))
            {
                rec = new LayerRecording();
                m_LayerRecordings[canvas] = rec;
            }
            return rec;
        }

        private bool AnyLayerRecording()
        {
            foreach (var kv in m_LayerRecordings)
                if (kv.Key != null && kv.Value.Samples.Count >= 2)
                    return true;
            return false;
        }

        // e.g. "레이어1 3.2초 · 레이어2 2.0초 · 선택 객체 1.5초"
        public string RecordingSummary()
        {
            var parts = new List<string>();
            var layers = new List<KeyValuePair<CanvasScript, LayerRecording>>(
                m_LayerRecordings);
            layers.Sort((a, b) => App.Scene.GetIndexOfCanvas(a.Key)
                .CompareTo(App.Scene.GetIndexOfCanvas(b.Key)));
            foreach (var kv in layers)
                if (kv.Key != null && kv.Value.Samples.Count >= 2)
                    parts.Add($"{LayerLabel(kv.Key)} {kv.Value.Duration:0.0}초");
            if (m_Samples.Count >= 2)
                parts.Add($"선택 객체 {m_Samples[m_Samples.Count - 1].Time:0.0}초");
            return parts.Count > 0 ? string.Join(" · ", parts) : "녹화 없음";
        }

        private string PlayingSummary()
        {
            var parts = new List<string>();
            foreach (var kv in m_LayerRecordings)
                if (kv.Key != null && kv.Value.Playing)
                    parts.Add(LayerLabel(kv.Key));
            if (m_SelectionPlaying) parts.Add("선택 객체");
            return parts.Count > 0 ? string.Join("+", parts) : "-";
        }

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
                ? "원격이동 ON: 조이스틱을 밀고 있을 때만 이동 · 녹화는 레이어별 (선택 없으면 활성 레이어)"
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

        // Explicit start/stop (separate, always-visible panel
        // buttons; the figmin1 single toggle read as "no stop
        // button"). Start auto-enables remote move. Target is the
        // selection when one exists, otherwise the active layer.
        public void StartRecording()
        {
            if (IsRecording)
            {
                Status = "이미 녹화 중이에요 — ■ 녹화 정지 버튼을 누르세요";
                StateChanged?.Invoke();
                return;
            }
            var sel = SelectionManager.m_Instance;
            bool hasSelection = sel != null && sel.HasSelection;
            CanvasScript canvas = App.ActiveCanvas;
            if (!hasSelection && canvas == null)
            {
                Status = "녹화할 레이어를 찾을 수 없어요";
                StateChanged?.Invoke();
                return;
            }
            if (!IsOn)
            {
                IsOn = true;
                m_HasPrevControllerPose = false;
            }
            StopPlaybackInternal(restorePose: true);
            m_RecordTarget = hasSelection
                ? RecordTarget.Selection : RecordTarget.Layer;
            m_RecordCanvas = hasSelection ? null : canvas;
            CurrentSamples.Clear();
            m_RecordStartTime = Time.time;
            m_NextSampleTime = 0f;
            IsRecording = true;
            AddSample(0f);
            Status = hasSelection
                ? "● 녹화 중 [선택 객체]: 조이스틱을 밀며 움직이세요. ■ 녹화 정지 → 전체 재생"
                : $"● 녹화 중 [{LayerLabel(canvas)}]: 조이스틱을 밀며 레이어를 움직이세요. ■ 녹화 정지 → 전체 재생";
            StateChanged?.Invoke();
        }

        public void StopRecording()
        {
            if (!IsRecording)
            {
                Status = HasRecording
                    ? "녹화 중이 아니에요. ▶ 전체 재생으로 녹화를 볼 수 있어요"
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
                Status = "재생 정지 (재생 시작 위치로 복귀) · " + RecordingSummary();
            }
            else if (HasRecording)
            {
                if (!IsOn)
                {
                    IsOn = true;
                    m_HasPrevControllerPose = false;
                }
                StartPlayback();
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
            m_RecordTarget = RecordTarget.None;
            m_RecordCanvas = null;
            m_Samples.Clear();
            m_LayerRecordings.Clear();
            Status = "모든 녹화 삭제됨 (레이어별 + 선택 객체)";
            StateChanged?.Invoke();
        }

        private void StopRecordingInternal(bool autoPlay)
        {
            if (!IsRecording) return;
            IsRecording = false;
            AddSample(Time.time - m_RecordStartTime);
            var samples = CurrentSamples;
            float duration = samples.Count > 0
                ? samples[samples.Count - 1].Time : 0f;
            string label = RecordTargetLabel;
            m_RecordTarget = RecordTarget.None;
            m_RecordCanvas = null;
            if (duration < kMinRecordingSeconds || samples.Count < 2)
            {
                samples.Clear();
                Status = $"[{label}] 녹화가 너무 짧아 버렸어요 (0.3초 이상 움직여 주세요)";
                return;
            }
            Status = $"녹화 완료 [{label}] {duration:0.0}초 · 전체: {RecordingSummary()}";
            if (autoPlay) StartPlayback();
        }

        // Play every layer recording simultaneously (each loops
        // its own duration), plus the selection slot when a
        // selection exists.
        private void StartPlayback()
        {
            EndSession();
            int started = 0;
            foreach (var kv in m_LayerRecordings)
            {
                var rec = kv.Value;
                rec.Playing = false;
                if (kv.Key == null || rec.Samples.Count < 2) continue;
                if (App.Scene != null && App.Scene.IsLayerDeleted(kv.Key))
                    continue;
                rec.PlayStartPose = kv.Key.Pose;
                rec.PlayTime = 0f;
                rec.Playing = true;
                started++;
            }
            m_SelectionPlaying = false;
            var sel = SelectionManager.m_Instance;
            if (m_Samples.Count >= 2 && sel != null && sel.HasSelection)
            {
                m_PlayStartPose = sel.SelectionTransform;
                m_PlayTime = 0f;
                m_SelectionPlaying = true;
                started++;
            }
            if (started == 0)
            {
                IsPlaying = false;
                Status = m_Samples.Count >= 2
                    ? "재생하려면 녹화한 객체를 다시 선택하세요 (레이어 녹화 없음)"
                    : "녹화가 없어요. ● 녹화 시작부터 누르세요";
                return;
            }
            IsPlaying = true;
            Status = $"▶ 전체 재생 중 [{PlayingSummary()}] · " +
                (PlayMode == FigminPlayMode.Loop ? "반복" : "왕복") +
                $" · {PlaySpeed:0.00}배속";
        }

        private void StopPlaybackInternal(bool restorePose)
        {
            if (!IsPlaying) return;
            IsPlaying = false;
            foreach (var kv in m_LayerRecordings)
            {
                if (!kv.Value.Playing) continue;
                kv.Value.Playing = false;
                if (restorePose && kv.Key != null)
                    kv.Key.Pose = kv.Value.PlayStartPose;
            }
            if (m_SelectionPlaying)
            {
                m_SelectionPlaying = false;
                var sel = SelectionManager.m_Instance;
                if (restorePose && sel != null && sel.HasSelection)
                {
                    sel.SelectionTransform = m_PlayStartPose;
                    SyncWidget(sel);
                }
            }
        }

        private void AddSample(float t)
        {
            TrTransform xf;
            if (m_RecordTarget == RecordTarget.Layer)
            {
                if (m_RecordCanvas == null) return;
                xf = m_RecordCanvas.Pose;
            }
            else
            {
                var sel = SelectionManager.m_Instance;
                if (sel == null || !sel.HasSelection) return;
                xf = sel.SelectionTransform;
            }
            CurrentSamples.Add(new Sample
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
            bool hasSelection = sel != null && sel.HasSelection;

            // Selection lost mid selection-recording: finalize and
            // KEEP the recording, never silently drop it.
            if (IsRecording && m_RecordTarget == RecordTarget.Selection &&
                !hasSelection)
            {
                StopRecordingInternal(autoPlay: false);
                if (m_Samples.Count >= 2)
                    Status += " — 선택이 풀려 녹화를 마쳤어요. 객체 다시 선택 후 ▶ 전체 재생";
                StateChanged?.Invoke();
            }

            // Sample first, before any controller-tracking / UI
            // early-outs, so recordings always get 30 Hz keyframes.
            SampleIfRecording();

            if (IsPlaying)
            {
                UpdatePlayback(sel);
                var b = InputManager.Brush;
                if (b != null && b.Transform != null)
                {
                    m_PrevControllerPos = b.Transform.position;
                    m_PrevControllerRot = b.Transform.rotation;
                    m_HasPrevControllerPose = true;
                }
                return;
            }

            bool recordingLayer = IsRecording &&
                m_RecordTarget == RecordTarget.Layer && m_RecordCanvas != null;
            if (!hasSelection && !recordingLayer)
            {
                EndSession();
                m_HasPrevControllerPose = false;
                return;
            }
            if (InputManager.m_Instance == null) return;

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

            // Do not fight UI interaction or an active selection grab.
            var controls = SketchControlsScript.m_Instance;
            if (controls != null &&
                (controls.IsUserInteractingWithUI() ||
                 controls.IsUserInteractingWithSelectionWidget()))
            {
                return;
            }

            Vector2 stick = brush.GetThumbStickValue();
            if (stick.magnitude < kStickDeadzone) stick = Vector2.zero;
            else stick = stick.normalized *
                ((stick.magnitude - kStickDeadzone) / (1f - kStickDeadzone));

            // Movement ONLY while the thumbstick is pushed, never
            // while selecting: selection stays stock behaviour and
            // several objects can be selected without scattering.
            bool selecting = (sel != null && sel.SelectionToolIsHot) ||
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
            m_LastActivityTime = Time.time;

            Transform attach = brush.Geometry != null
                ? brush.Geometry.ToolAttachPoint : brush.Transform;
            Vector3 centre = recordingLayer
                ? m_RecordCanvas.Pose.translation
                : (sel.SelectionWidgetInstance != null
                    ? sel.SelectionWidgetInstance.transform.position
                    : App.Scene.SelectionCanvas.Pose.translation);
            float dist = Vector3.Distance(controllerPos, centre);
            float distFactor = Mathf.Clamp(dist, 0.7f, 3.5f) / 1.5f;
            Vector3 stickDelta = (attach.forward * stick.y + attach.right * stick.x) *
                (kBaseSpeed * SpeedScale * distFactor * Time.deltaTime);
            Vector3 worldDelta = controllerDelta + stickDelta;
            float rotAngle = Quaternion.Angle(Quaternion.identity, controllerRotDelta);
            if (worldDelta.sqrMagnitude <= 0f && rotAngle <= 0.01f) return;

            if (recordingLayer)
            {
                ApplyLayerDelta(worldDelta, controllerRotDelta, centre);
            }
            else
            {
                if (!m_SessionActive) BeginSession(sel);
                ApplyWorldDelta(sel, worldDelta, controllerRotDelta, centre);
                RecordMove(sel, final: false);
            }

            if (m_SessionActive && !IsRecording &&
                Time.time - m_LastActivityTime > kIdleFinalizeSeconds)
            {
                EndSession();
            }
        }

        private void SampleIfRecording()
        {
            if (!IsRecording) return;
            float t = Time.time - m_RecordStartTime;
            if (t >= m_NextSampleTime)
            {
                AddSample(t);
                m_NextSampleTime = t + kSampleInterval;
            }
        }

        private static TrTransform SampleAt(List<Sample> samples,
            float playTime, FigminPlayMode mode)
        {
            float duration = samples[samples.Count - 1].Time;
            float t;
            if (mode == FigminPlayMode.Loop)
            {
                t = Mathf.Repeat(playTime, duration);
            }
            else
            {
                float cycle = Mathf.Repeat(playTime, duration * 2f);
                t = cycle <= duration ? cycle : duration * 2f - cycle;
            }
            int i = samples.Count - 2;
            while (i > 0 && samples[i].Time > t) i--;
            Sample a = samples[i];
            Sample b = samples[i + 1];
            float span = Mathf.Max(b.Time - a.Time, 1e-4f);
            float f = Mathf.Clamp01((t - a.Time) / span);
            return TrTransform.TRS(
                Vector3.Lerp(a.Translation, b.Translation, f),
                Quaternion.Slerp(a.Rotation, b.Rotation, f),
                Mathf.Lerp(a.Scale, b.Scale, f));
        }

        private void UpdatePlayback(SelectionManager sel)
        {
            bool any = false;
            foreach (var kv in m_LayerRecordings)
            {
                var rec = kv.Value;
                if (!rec.Playing || kv.Key == null) continue;
                any = true;
                rec.PlayTime += Time.deltaTime * PlaySpeed;
                kv.Key.Pose = SampleAt(rec.Samples, rec.PlayTime, PlayMode);
            }
            if (m_SelectionPlaying && sel != null && sel.HasSelection &&
                m_Samples.Count >= 2)
            {
                any = true;
                m_PlayTime += Time.deltaTime * PlaySpeed;
                sel.SelectionTransform =
                    SampleAt(m_Samples, m_PlayTime, PlayMode);
                SyncWidget(sel);
            }
            if (!any) StopPlaybackInternal(restorePose: false);
        }

        private void ApplyLayerDelta(Vector3 worldDelta,
            Quaternion worldRotDelta, Vector3 centre)
        {
            TrTransform pose = m_RecordCanvas.Pose;
            pose.translation = centre + worldDelta +
                worldRotDelta * (pose.translation - centre);
            pose.rotation = worldRotDelta * pose.rotation;
            m_RecordCanvas.Pose = pose;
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
