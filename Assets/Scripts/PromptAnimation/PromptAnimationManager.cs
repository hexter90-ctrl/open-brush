// Prompt-driven sketch animation (v3 core, extended to 32 presets + path mode).
//
// A set of rules animates either a whole layer (by composing an offset pose
// on top of the layer canvas's stored base pose) or a fixed set of strokes
// (by transforming their batched geometry in place, leaving control points
// untouched). Because neither path modifies the underlying sketch data, the
// animation can be removed at any time by restoring base poses / applying
// inverse geometry transforms, and saving never bakes the animation offset
// into the .tilt file. Rules themselves are saved in sketch metadata (see
// SketchMetadata.PromptAnimations) and restored on load.
//
// This file is the core only: no UI and no voice input. The UI stage drives
// it through the public API on PromptAnimationManager.

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace TiltBrush
{
    // Stored in sketch metadata by name (see SketchMetadata), so existing
    // values must keep their names; new presets are appended only.
    // The first 32 (Sway..Sparkle) are the user-facing presets shown in the
    // panel (8 per page x 4 pages). PathFollow is the separate path mode.
    public enum PromptAnimPreset
    {
        None,
        Sway,
        Float,
        Spin,
        Pulse,
        Orbit,
        Reveal,
        Wave,
        Bounce,
        Pendulum,
        Jelly,
        ColorCycle,
        DrawReplay,
        ScatterGather,
        BeatReact,
        SpiralUp,
        FigureEight,
        Zigzag,
        RollerCoaster,
        Wind,
        Quake,
        Breathe,
        Twist,
        Droplet,
        Shatter,
        Melt,
        Inflate,
        Fade,
        Blink,
        Afterimage,
        BurstIn,
        Vortex,
        Sparkle,
        PathFollow,
    }

    public enum PromptAnimPathMode
    {
        Loop,
        PingPong,
        Once,
    }

    public enum PromptAnimTargetType
    {
        Layer,
        Strokes,
    }

    /// One animation rule. Plain data: the manager keeps all runtime state
    /// (bound stroke objects, base poses, accumulated time) separately, so
    /// rules can be copied to/from sketch metadata freely.
    ///
    /// StrokeIndices are indices into SketchMemoryScript's memory list.
    /// They are captured when the rule is applied/restored and refreshed
    /// from the bound stroke objects at save time, because undo/redo and
    /// new strokes shift memory-list positions during a session.
    public class PromptAnimationRule
    {
        public PromptAnimTargetType TargetType { get; set; }
        /// Index into App.Scene.LayerCanvases (0 = main canvas). For stroke
        /// rules this is informational only: the layer the strokes came from.
        public int LayerIndex { get; set; } = -1;
        /// Memory-list indices of the target strokes. Null for layer rules.
        public int[] StrokeIndices { get; set; }
        public PromptAnimPreset Preset { get; set; }
        /// Rate multiplier; 1 is the preset's natural speed.
        public float Speed { get; set; } = 1f;
        /// Size multiplier; 1 is the preset's natural size. For Spin this
        /// scales the rotation rate, for Reveal it has no effect.
        public float Amplitude { get; set; } = 1f;
        /// Phase offset in cycles (0..1).
        public float Phase { get; set; }
        /// The prompt text that created this rule, if any.
        public string Prompt { get; set; }
        /// True when a per-stroke preset (Wave, ScatterGather, colour
        /// presets, ...) was applied to a whole layer: the rule binds the
        /// layer's strokes at apply time instead of the layer pose, so each
        /// stroke can move/tint individually. Strokes drawn afterwards are
        /// not included until the preset is re-applied.
        public bool AppliedToLayer { get; set; }
        /// PathFollow only: captured path points as offsets from the first
        /// captured point, in the target's parent space (scene/local space
        /// for layers, canvas space for strokes). Relative offsets survive
        /// save/load and layer moves.
        public Vector3[] PathPoints { get; set; }
        public PromptAnimPathMode PathMode { get; set; } = PromptAnimPathMode.Loop;
        /// Rotate the target to face the path tangent while moving.
        public bool PathFaceDirection { get; set; }
        /// Path travel speed in parent-space units per second.
        public float PathSpeed { get; set; } = 0.35f;
    }

    public class PromptAnimationManager : MonoBehaviour
    {
        private const float kMinSpeed = 0.05f;
        private const float kMaxSpeed = 8f;
        private const float kMinAmplitude = 0.05f;
        private const float kMaxAmplitude = 4f;
        private const float kMaxGlobalSpeed = 4f;
        // Reveal scales towards this instead of 0 so transforms stay invertible.
        private const float kMinRevealScale = 0.001f;

        private static PromptAnimationManager s_Instance;

        public static PromptAnimationManager Instance
        {
            get
            {
                EnsureInstance();
                return s_Instance;
            }
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            s_Instance = null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void InitializeOnLoad()
        {
            EnsureInstance();
        }

        private static void EnsureInstance()
        {
            if (s_Instance != null)
            {
                return;
            }
            var gameObject = new GameObject("PromptAnimationManager");
            DontDestroyOnLoad(gameObject);
            s_Instance = gameObject.AddComponent<PromptAnimationManager>();
        }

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

        // ---- Runtime state (not serialized) ----

        private class RuleRuntime
        {
            /// Accumulated animation cycles (already includes speed/frequency).
            public float Cycles;
            /// Resolved canvas for layer rules.
            public CanvasScript Canvas;
            /// Bound stroke objects for stroke rules.
            public List<Stroke> BoundStrokes = new List<Stroke>();
            /// Rotation/scale centre for layer rules, in scene space
            /// (the space canvas LocalPose lives in).
            public Vector3 Center;
            /// Bounds diagonal used to scale translation amplitudes.
            public float Size = 1f;
            public bool HasCenter;
            /// PathFollow progress as a fraction of total path length.
            public float PathProgress;
            public float PathDirection = 1f;
            public float[] PathCumulative;
            public float PathLength;
            public Vector3[] PathCacheSource;
            // Per-frame sampled path point/tangent cache (stroke rules
            // would otherwise resample the path for every stroke).
            public int PathSampleFrame = -1;
            public float PathSampleProgress = -1f;
            public Vector3 PathSamplePoint;
            public Vector3 PathSampleTangent;
        }

        private class LayerState
        {
            public TrTransform BaseLocalPose;
            public TrTransform LastWrittenLocalPose;
            public TrTransform LastOffset = TrTransform.identity;
            public bool OffsetWritten;
        }

        private class StrokeState
        {
            /// Absolute geometry transform currently applied to the stroke.
            public TrTransform Applied = TrTransform.identity;
            public CanvasScript LastCanvas;
            public Stroke.Type LastType = Stroke.Type.NotCreated;
            /// Centre in the stroke's current canvas space.
            public Vector3 Center;
            public float Size = 1f;
            public bool HasCenter;
            public bool WarnedNotBatched;
            /// First/last control point positions, sampled to detect
            /// external edits that rebuild geometry from control points
            /// (which drops our offset) without changing canvas.
            public Vector3 FirstControlPoint;
            public Vector3 LastControlPoint;
            public bool HasControlPointSample;
            /// Snapshot of the stroke's original vertex colours, taken
            /// before the first colour tint is applied.
            public Color32[] OriginalColors;
            public Color AppliedTint = Color.white;
            public bool HasTint;
            public float LastTintTime;
        }

        private readonly List<PromptAnimationRule> m_Rules = new List<PromptAnimationRule>();
        private readonly Dictionary<PromptAnimationRule, RuleRuntime> m_Runtimes =
            new Dictionary<PromptAnimationRule, RuleRuntime>();
        private readonly Dictionary<CanvasScript, LayerState> m_LayerStates =
            new Dictionary<CanvasScript, LayerState>();
        private readonly Dictionary<Stroke, StrokeState> m_StrokeStates =
            new Dictionary<Stroke, StrokeState>();

        private bool m_IsPlaying;
        private bool m_Suspended;
        private float m_GlobalSpeed = 1f;
        /// Smoothed mic level for BeatReact (fast attack, slow decay).
        private float m_BeatLevel;

        // Path-mode settings from the panel; applied to the next recording
        // and to existing path rules on the current target.
        private PromptAnimPathMode m_PathModeSetting = PromptAnimPathMode.Loop;
        private bool m_PathFaceSetting;
        private float m_PathSpeedSetting = 0.35f;

        // Path capture state.
        private bool m_PathRecording;
        private PromptAnimTargetType m_CaptureTargetType;
        private CanvasScript m_CaptureCanvas;
        private int m_CaptureLayerIndex = -1;
        private List<Stroke> m_CaptureStrokes;
        private readonly List<Vector3> m_CapturePoints = new List<Vector3>();
        private Vector3 m_CaptureFirstPoint;
        private bool m_CaptureHasFirst;
        private float m_CaptureMinDist = 0.01f;

        /// Fired when rules, play state or global speed change. For UI refresh.
        public event Action StateChanged;

        public bool IsPlaying => m_IsPlaying;
        public float GlobalSpeed => m_GlobalSpeed;
        public IReadOnlyList<PromptAnimationRule> Rules => m_Rules;
        public bool IsPathRecording => m_PathRecording;
        public int PathCapturePointCount => m_CapturePoints.Count;
        public PromptAnimPathMode PathModeSetting => m_PathModeSetting;
        public bool PathFaceSetting => m_PathFaceSetting;
        public float PathSpeedSetting => m_PathSpeedSetting;

        public int BoundStrokeCount(PromptAnimationRule rule)
        {
            return rule != null && m_Runtimes.TryGetValue(rule, out var rt)
                ? rt.BoundStrokes.Count
                : 0;
        }

        public void RemoveRuleAt(int index)
        {
            if (index >= 0 && index < m_Rules.Count)
            {
                RemoveRule(m_Rules[index]);
            }
        }

        // ---- Playback control ----

        public void Play()
        {
            m_IsPlaying = true;
            m_Suspended = false;
            ApplyFrame(0f);
            StateChanged?.Invoke();
        }

        /// Pauses and returns everything to its base pose / original geometry.
        /// Rule times are kept, so Play() resumes where the animation left off.
        public void Pause()
        {
            m_IsPlaying = false;
            RestoreAllOffsets();
            StateChanged?.Invoke();
        }

        public void TogglePlay()
        {
            if (m_IsPlaying)
            {
                Pause();
            }
            else
            {
                Play();
            }
        }

        public void SetGlobalSpeed(float speed)
        {
            m_GlobalSpeed = Mathf.Clamp(Sanitize(speed, 1f), 0f, kMaxGlobalSpeed);
            StateChanged?.Invoke();
        }

        /// Temporarily removes all animation offsets (base poses restored,
        /// stroke geometry inverted) without pausing or dropping rules.
        /// Used before saving/exporting and by UI that needs a clean scene.
        public void RestoreBasePoses()
        {
            m_Suspended = true;
            RestoreAllOffsets();
        }

        /// Re-applies animation offsets after RestoreBasePoses().
        public void ResumeOffsets()
        {
            m_Suspended = false;
            if (m_IsPlaying)
            {
                ApplyFrame(0f);
            }
        }

        /// Removes every rule after restoring base poses/geometry.
        public void ClearAll()
        {
            CancelPathCapture();
            RestoreAllOffsets();
            m_Rules.Clear();
            m_Runtimes.Clear();
            m_LayerStates.Clear();
            m_StrokeStates.Clear();
            m_IsPlaying = false;
            m_Suspended = false;
            StateChanged?.Invoke();
        }

        /// Full reset for a new/loaded sketch: ClearAll plus global speed.
        public void ResetAll()
        {
            ClearAll();
            m_GlobalSpeed = 1f;
        }

        // ---- Applying rules ----

        /// Adds (or updates) a preset rule on the active layer and starts
        /// playing. Re-applying the same preset to the same target updates
        /// that rule instead of stacking a duplicate; different presets on
        /// the same target compose. Returns the rule, or null for None.
        public PromptAnimationRule ApplyPresetToActiveLayer(
            PromptAnimPreset preset, string prompt = null)
        {
            int layerIndex = ActiveLayerIndex();
            if (layerIndex < 0)
            {
                return null;
            }
            return ApplyPresetToLayer(preset, layerIndex, prompt);
        }

        /// Like ApplyPresetToActiveLayer, but targets the selected strokes
        /// when there is a selection. Note selected strokes live on the
        /// selection canvas; the rule binds the stroke objects, so it keeps
        /// working after deselection returns them to their own layers.
        public PromptAnimationRule ApplyPresetToSelectionOrActiveLayer(
            PromptAnimPreset preset, string prompt = null)
        {
            var selected = SelectedStrokes();
            if (selected.Count > 0)
            {
                return ApplyPresetToStrokes(preset, selected, prompt);
            }
            return ApplyPresetToActiveLayer(preset, prompt);
        }

        /// Removes the given preset from the selection (if any) or active
        /// layer. Returns true if a rule was removed.
        public bool RemovePresetFromSelectionOrActiveLayer(PromptAnimPreset preset)
        {
            var rule = FindRuleForSelectionOrActiveLayer(preset);
            if (rule == null)
            {
                return false;
            }
            RemoveRule(rule);
            return true;
        }

        public bool IsPresetActiveOnSelectionOrActiveLayer(PromptAnimPreset preset)
        {
            return FindRuleForSelectionOrActiveLayer(preset) != null;
        }

        public void RemoveRule(PromptAnimationRule rule)
        {
            if (rule == null || !m_Rules.Remove(rule))
            {
                return;
            }
            m_Runtimes.Remove(rule);
            ReconcileNow();
            StateChanged?.Invoke();
        }

        /// Presets that need per-stroke phase/offset or vertex-colour
        /// tinting. Applied to a layer they bind that layer's current
        /// strokes (AppliedToLayer) instead of offsetting the layer pose;
        /// applied to an empty layer they fall back to a layer rule.
        private static bool IsPerStrokePreset(PromptAnimPreset preset)
        {
            switch (preset)
            {
                case PromptAnimPreset.Wave:
                case PromptAnimPreset.ColorCycle:
                case PromptAnimPreset.DrawReplay:
                case PromptAnimPreset.ScatterGather:
                case PromptAnimPreset.Droplet:
                case PromptAnimPreset.Shatter:
                case PromptAnimPreset.Fade:
                case PromptAnimPreset.Blink:
                case PromptAnimPreset.Afterimage:
                case PromptAnimPreset.Sparkle:
                    return true;
                default:
                    return false;
            }
        }

        private List<Stroke> StrokesOnLayer(int layerIndex)
        {
            return MemoryList()
                .Where(stroke => stroke != null && stroke.IsGeometryEnabled &&
                                 LayerIndexOfStroke(stroke) == layerIndex)
                .ToList();
        }

        private PromptAnimationRule ApplyPresetToLayer(
            PromptAnimPreset preset, int layerIndex, string prompt)
        {
            if (preset == PromptAnimPreset.None)
            {
                return null;
            }
            var canvas = CanvasByLayerIndex(layerIndex);
            if (canvas == null)
            {
                return null;
            }
            if (IsPerStrokePreset(preset))
            {
                var layerStrokes = StrokesOnLayer(layerIndex);
                if (layerStrokes.Count > 0)
                {
                    var strokeRule = ApplyPresetToStrokes(preset, layerStrokes, prompt);
                    if (strokeRule != null)
                    {
                        strokeRule.AppliedToLayer = true;
                        strokeRule.LayerIndex = layerIndex;
                    }
                    return strokeRule;
                }
            }
            var rule = m_Rules.FirstOrDefault(r =>
                r.TargetType == PromptAnimTargetType.Layer &&
                r.Preset == preset &&
                m_Runtimes.TryGetValue(r, out var rt) && rt.Canvas == canvas);
            if (rule == null)
            {
                rule = new PromptAnimationRule
                {
                    TargetType = PromptAnimTargetType.Layer,
                    Preset = preset,
                };
                m_Rules.Add(rule);
                m_Runtimes[rule] = new RuleRuntime();
            }
            rule.LayerIndex = layerIndex;
            rule.AppliedToLayer = false;
            rule.StrokeIndices = null;
            if (prompt != null)
            {
                rule.Prompt = prompt;
            }
            var runtime = m_Runtimes[rule];
            runtime.Canvas = canvas;
            runtime.HasCenter = false;
            EnsureLayerState(canvas);
            StartPlaying();
            StateChanged?.Invoke();
            return rule;
        }

        private PromptAnimationRule ApplyPresetToStrokes(
            PromptAnimPreset preset, List<Stroke> strokes, string prompt)
        {
            if (preset == PromptAnimPreset.None || strokes.Count == 0)
            {
                return null;
            }
            var indices = MemoryIndicesOf(strokes);
            var rule = m_Rules.FirstOrDefault(r =>
                r.TargetType == PromptAnimTargetType.Strokes &&
                r.Preset == preset &&
                m_Runtimes.TryGetValue(r, out var rt) &&
                rt.BoundStrokes.Count == strokes.Count &&
                rt.BoundStrokes.All(strokes.Contains));
            if (rule == null)
            {
                rule = new PromptAnimationRule
                {
                    TargetType = PromptAnimTargetType.Strokes,
                    Preset = preset,
                };
                m_Rules.Add(rule);
                m_Runtimes[rule] = new RuleRuntime();
            }
            rule.StrokeIndices = indices;
            rule.AppliedToLayer = false;
            rule.LayerIndex = LayerIndexOfStroke(strokes[0]);
            if (prompt != null)
            {
                rule.Prompt = prompt;
            }
            m_Runtimes[rule].BoundStrokes = new List<Stroke>(strokes);
            StartPlaying();
            StateChanged?.Invoke();
            return rule;
        }

        private void StartPlaying()
        {
            m_IsPlaying = true;
            m_Suspended = false;
            ApplyFrame(0f);
        }

        private PromptAnimationRule FindRuleForSelectionOrActiveLayer(PromptAnimPreset preset)
        {
            var selected = SelectedStrokes();
            if (selected.Count > 0)
            {
                return m_Rules.FirstOrDefault(r =>
                    r.TargetType == PromptAnimTargetType.Strokes &&
                    r.Preset == preset &&
                    m_Runtimes.TryGetValue(r, out var rt) &&
                    rt.BoundStrokes.Count == selected.Count &&
                    rt.BoundStrokes.All(selected.Contains));
            }
            int layerIndex = ActiveLayerIndex();
            var canvas = layerIndex >= 0 ? CanvasByLayerIndex(layerIndex) : null;
            if (canvas == null)
            {
                return null;
            }
            return m_Rules.FirstOrDefault(r =>
                r.Preset == preset &&
                ((r.TargetType == PromptAnimTargetType.Layer &&
                  m_Runtimes.TryGetValue(r, out var rt) && rt.Canvas == canvas) ||
                 (r.TargetType == PromptAnimTargetType.Strokes &&
                  r.AppliedToLayer && r.LayerIndex == layerIndex)));
        }

        // ---- Path mode (record brush-tip path, then follow it) ----

        /// Starts recording a path for the selected strokes (if any) or the
        /// active layer. While recording, Update() samples the brush
        /// controller tip position; EndPathCapture() turns the samples into
        /// a PathFollow rule. Returns false when there is no target.
        public bool BeginPathCapture()
        {
            var selected = SelectedStrokes();
            m_CaptureStrokes = null;
            m_CaptureCanvas = null;
            if (selected.Count > 0)
            {
                m_CaptureTargetType = PromptAnimTargetType.Strokes;
                m_CaptureStrokes = selected;
                m_CaptureLayerIndex = LayerIndexOfStroke(selected[0]);
                m_CaptureCanvas = SafeCanvas(selected[0]);
            }
            else
            {
                int layerIndex = ActiveLayerIndex();
                var canvas = layerIndex >= 0 ? CanvasByLayerIndex(layerIndex) : null;
                if (canvas == null)
                {
                    return false;
                }
                m_CaptureTargetType = PromptAnimTargetType.Layer;
                m_CaptureCanvas = canvas;
                m_CaptureLayerIndex = layerIndex;
            }
            m_CapturePoints.Clear();
            m_CaptureHasFirst = false;
            m_CaptureMinDist = 0.01f;
            m_PathRecording = true;
            SamplePathCapture();
            StateChanged?.Invoke();
            return true;
        }

        /// Finishes recording and creates/updates the PathFollow rule on the
        /// captured target. Returns the rule, or null if fewer than two
        /// points were captured (recording is cancelled then).
        public PromptAnimationRule EndPathCapture()
        {
            if (!m_PathRecording)
            {
                return null;
            }
            SamplePathCapture();
            m_PathRecording = false;
            if (m_CapturePoints.Count < 2)
            {
                m_CapturePoints.Clear();
                StateChanged?.Invoke();
                return null;
            }
            var points = m_CapturePoints.ToArray();
            m_CapturePoints.Clear();

            PromptAnimationRule rule;
            if (m_CaptureTargetType == PromptAnimTargetType.Strokes &&
                m_CaptureStrokes != null && m_CaptureStrokes.Count > 0)
            {
                rule = ApplyPresetToStrokes(
                    PromptAnimPreset.PathFollow, m_CaptureStrokes, null);
            }
            else if (m_CaptureCanvas != null)
            {
                // Recompute the index: layers may have been added/removed
                // while recording.
                int layerIndex = LayerIndexOfCanvas(m_CaptureCanvas);
                rule = layerIndex >= 0
                    ? ApplyPresetToLayer(
                        PromptAnimPreset.PathFollow, layerIndex, null)
                    : null;
            }
            else
            {
                StateChanged?.Invoke();
                return null;
            }
            if (rule == null)
            {
                StateChanged?.Invoke();
                return null;
            }
            rule.PathPoints = points;
            rule.PathMode = m_PathModeSetting;
            rule.PathFaceDirection = m_PathFaceSetting;
            rule.PathSpeed = m_PathSpeedSetting;
            var runtime = m_Runtimes[rule];
            runtime.PathProgress = 0f;
            runtime.PathDirection = 1f;
            runtime.PathCacheSource = null;
            runtime.PathSampleFrame = -1;
            StartPlaying();
            StateChanged?.Invoke();
            return rule;
        }

        public void CancelPathCapture()
        {
            if (!m_PathRecording)
            {
                return;
            }
            m_PathRecording = false;
            m_CapturePoints.Clear();
            StateChanged?.Invoke();
        }

        /// Panel record button: starts capture, or finishes it.
        /// Returns the created rule when finishing, otherwise null.
        public PromptAnimationRule TogglePathCapture()
        {
            if (m_PathRecording)
            {
                return EndPathCapture();
            }
            BeginPathCapture();
            return null;
        }

        public bool HasPathRuleOnSelectionOrActiveLayer()
        {
            return FindRuleForSelectionOrActiveLayer(PromptAnimPreset.PathFollow) != null;
        }

        public PromptAnimPathMode CyclePathModeSetting()
        {
            m_PathModeSetting = (PromptAnimPathMode)
                (((int)m_PathModeSetting + 1) % 3);
            foreach (var rule in PathRulesOnSelectionOrActiveLayer())
            {
                rule.PathMode = m_PathModeSetting;
            }
            StateChanged?.Invoke();
            return m_PathModeSetting;
        }

        public bool TogglePathFaceSetting()
        {
            m_PathFaceSetting = !m_PathFaceSetting;
            foreach (var rule in PathRulesOnSelectionOrActiveLayer())
            {
                rule.PathFaceDirection = m_PathFaceSetting;
            }
            StateChanged?.Invoke();
            return m_PathFaceSetting;
        }

        public void SetPathSpeedSetting(float speed)
        {
            m_PathSpeedSetting = Mathf.Clamp(Sanitize(speed, 0.35f), 0.05f, 2f);
            foreach (var rule in PathRulesOnSelectionOrActiveLayer())
            {
                rule.PathSpeed = m_PathSpeedSetting;
            }
            // No StateChanged: called from a slider drag.
        }

        private List<PromptAnimationRule> PathRulesOnSelectionOrActiveLayer()
        {
            return RulesOnSelectionOrActiveLayer()
                .Where(r => r.Preset == PromptAnimPreset.PathFollow).ToList();
        }

        private void Update()
        {
            if (m_PathRecording)
            {
                SamplePathCapture();
            }
        }

        /// Samples the brush controller tip into the capture list, as an
        /// offset from the first sampled point in the target's parent
        /// space. Points closer than m_CaptureMinDist are skipped; past
        /// 512 points the list is decimated and the spacing doubled, so a
        /// long recording stays bounded.
        private void SamplePathCapture()
        {
            if (InputManager.m_Instance == null)
            {
                return;
            }
            Transform attach = InputManager.m_Instance.GetBrushControllerAttachPoint();
            if (attach == null)
            {
                return;
            }
            Vector3 world = attach.position;
            Vector3 point;
            if (m_CaptureTargetType == PromptAnimTargetType.Strokes)
            {
                point = m_CaptureCanvas != null
                    ? m_CaptureCanvas.transform.InverseTransformPoint(world)
                    : world;
            }
            else
            {
                Transform parent = m_CaptureCanvas != null
                    ? m_CaptureCanvas.transform.parent
                    : null;
                point = parent != null ? parent.InverseTransformPoint(world) : world;
            }
            if (!m_CaptureHasFirst)
            {
                m_CaptureFirstPoint = point;
                m_CaptureHasFirst = true;
                m_CapturePoints.Add(Vector3.zero);
                return;
            }
            Vector3 offset = point - m_CaptureFirstPoint;
            if (m_CapturePoints.Count > 0 &&
                Vector3.Distance(offset, m_CapturePoints[m_CapturePoints.Count - 1]) <
                    m_CaptureMinDist)
            {
                return;
            }
            m_CapturePoints.Add(offset);
            if (m_CapturePoints.Count > 512)
            {
                var decimated = new List<Vector3>(257);
                for (int i = 0; i < m_CapturePoints.Count; i += 2)
                {
                    decimated.Add(m_CapturePoints[i]);
                }
                if (decimated[decimated.Count - 1] !=
                    m_CapturePoints[m_CapturePoints.Count - 1])
                {
                    decimated.Add(m_CapturePoints[m_CapturePoints.Count - 1]);
                }
                m_CapturePoints.Clear();
                m_CapturePoints.AddRange(decimated);
                m_CaptureMinDist *= 2f;
            }
        }

        // ---- Prompt text ----

        // Longest keywords are matched first and blanked out (see
        // ApplyPromptText), which resolves overlaps: 흔들려 (Quake) beats
        // 흔들 (Sway), 소용돌이 (Vortex) beats 돌 (Spin), 돌아다니 (Orbit)
        // beats 돌, 사라졌다 나타나 (Fade) beats 나타나 (Reveal).
        // 바람 maps to Wind (not Sway) and beat/비트 to BeatReact.
        private static readonly (string Keyword, PromptAnimPreset Preset)[] kPresetKeywords =
        {
            ("흔들흔들", PromptAnimPreset.Sway), ("흔들", PromptAnimPreset.Sway),
            ("살랑", PromptAnimPreset.Sway), ("sway", PromptAnimPreset.Sway),
            ("둥실", PromptAnimPreset.Float), ("떠다니", PromptAnimPreset.Float),
            ("떠올", PromptAnimPreset.Float), ("떠", PromptAnimPreset.Float),
            ("float", PromptAnimPreset.Float),
            ("회전", PromptAnimPreset.Spin), ("빙글", PromptAnimPreset.Spin),
            ("돌려", PromptAnimPreset.Spin), ("돌아", PromptAnimPreset.Spin),
            ("돌", PromptAnimPreset.Spin), ("spin", PromptAnimPreset.Spin),
            ("rotate", PromptAnimPreset.Spin),
            ("맥동", PromptAnimPreset.Pulse), ("심장", PromptAnimPreset.Pulse),
            ("두근", PromptAnimPreset.Pulse), ("커졌", PromptAnimPreset.Pulse),
            ("커지", PromptAnimPreset.Pulse), ("커져", PromptAnimPreset.Pulse),
            ("pulse", PromptAnimPreset.Pulse),
            ("궤도", PromptAnimPreset.Orbit), ("돌아다", PromptAnimPreset.Orbit),
            ("공전", PromptAnimPreset.Orbit), ("맴돌", PromptAnimPreset.Orbit),
            ("orbit", PromptAnimPreset.Orbit), ("circle", PromptAnimPreset.Orbit),
            ("등장", PromptAnimPreset.Reveal), ("나타나", PromptAnimPreset.Reveal),
            ("생겨", PromptAnimPreset.Reveal), ("reveal", PromptAnimPreset.Reveal),
            ("appear", PromptAnimPreset.Reveal),
            ("물결", PromptAnimPreset.Wave), ("파도", PromptAnimPreset.Wave),
            ("wave", PromptAnimPreset.Wave),
            ("통통", PromptAnimPreset.Bounce), ("바운스", PromptAnimPreset.Bounce),
            ("튀어", PromptAnimPreset.Bounce), ("bounce", PromptAnimPreset.Bounce),
            ("진자", PromptAnimPreset.Pendulum), ("시계추", PromptAnimPreset.Pendulum),
            ("pendulum", PromptAnimPreset.Pendulum),
            ("젤리", PromptAnimPreset.Jelly), ("말랑", PromptAnimPreset.Jelly),
            ("jelly", PromptAnimPreset.Jelly),
            ("색순환", PromptAnimPreset.ColorCycle), ("무지개", PromptAnimPreset.ColorCycle),
            ("색깔", PromptAnimPreset.ColorCycle), ("컬러", PromptAnimPreset.ColorCycle),
            ("rainbow", PromptAnimPreset.ColorCycle),
            ("color cycle", PromptAnimPreset.ColorCycle),
            ("다시 그려", PromptAnimPreset.DrawReplay),
            ("다시그려", PromptAnimPreset.DrawReplay),
            ("그리기 재생", PromptAnimPreset.DrawReplay),
            ("리플레이", PromptAnimPreset.DrawReplay),
            ("replay", PromptAnimPreset.DrawReplay),
            ("흩어졌다", PromptAnimPreset.ScatterGather),
            ("흩어져", PromptAnimPreset.ScatterGather),
            ("흩어", PromptAnimPreset.ScatterGather),
            ("scatter", PromptAnimPreset.ScatterGather),
            ("비트", PromptAnimPreset.BeatReact), ("박자", PromptAnimPreset.BeatReact),
            ("음악에 맞춰", PromptAnimPreset.BeatReact),
            ("소리에 반응", PromptAnimPreset.BeatReact),
            ("오디오 반응", PromptAnimPreset.BeatReact),
            ("beat", PromptAnimPreset.BeatReact),
            ("나선", PromptAnimPreset.SpiralUp), ("spiral", PromptAnimPreset.SpiralUp),
            ("8자", PromptAnimPreset.FigureEight), ("팔자", PromptAnimPreset.FigureEight),
            ("figure eight", PromptAnimPreset.FigureEight),
            ("지그재그", PromptAnimPreset.Zigzag), ("zigzag", PromptAnimPreset.Zigzag),
            ("롤러코스터", PromptAnimPreset.RollerCoaster),
            ("roller", PromptAnimPreset.RollerCoaster),
            ("바람", PromptAnimPreset.Wind), ("wind", PromptAnimPreset.Wind),
            ("지진", PromptAnimPreset.Quake), ("흔들려", PromptAnimPreset.Quake),
            ("떨려", PromptAnimPreset.Quake), ("떨림", PromptAnimPreset.Quake),
            ("quake", PromptAnimPreset.Quake),
            ("숨쉬", PromptAnimPreset.Breathe), ("숨 쉬", PromptAnimPreset.Breathe),
            ("호흡", PromptAnimPreset.Breathe), ("breathe", PromptAnimPreset.Breathe),
            ("비틀어", PromptAnimPreset.Twist), ("비틀", PromptAnimPreset.Twist),
            ("twist", PromptAnimPreset.Twist),
            ("물방울", PromptAnimPreset.Droplet), ("방울", PromptAnimPreset.Droplet),
            ("droplet", PromptAnimPreset.Droplet),
            ("파편", PromptAnimPreset.Shatter), ("산산조각", PromptAnimPreset.Shatter),
            ("깨져", PromptAnimPreset.Shatter), ("shatter", PromptAnimPreset.Shatter),
            ("녹아내려", PromptAnimPreset.Melt), ("녹아", PromptAnimPreset.Melt),
            ("melt", PromptAnimPreset.Melt),
            ("부풀어", PromptAnimPreset.Inflate), ("부풀", PromptAnimPreset.Inflate),
            ("풍선", PromptAnimPreset.Inflate), ("inflate", PromptAnimPreset.Inflate),
            ("사라졌다 나타나", PromptAnimPreset.Fade),
            ("페이드", PromptAnimPreset.Fade), ("사라져", PromptAnimPreset.Fade),
            ("투명해", PromptAnimPreset.Fade), ("fade", PromptAnimPreset.Fade),
            ("깜빡여", PromptAnimPreset.Blink), ("깜빡", PromptAnimPreset.Blink),
            ("점멸", PromptAnimPreset.Blink), ("blink", PromptAnimPreset.Blink),
            ("잔상", PromptAnimPreset.Afterimage),
            ("afterimage", PromptAnimPreset.Afterimage),
            ("폭발", PromptAnimPreset.BurstIn), ("팡", PromptAnimPreset.BurstIn),
            ("burst", PromptAnimPreset.BurstIn),
            ("소용돌이", PromptAnimPreset.Vortex), ("회오리", PromptAnimPreset.Vortex),
            ("vortex", PromptAnimPreset.Vortex),
            ("별빛", PromptAnimPreset.Sparkle), ("반짝여", PromptAnimPreset.Sparkle),
            ("반짝", PromptAnimPreset.Sparkle), ("sparkle", PromptAnimPreset.Sparkle),
        };

        private static readonly string[] kPathRecordKeywords =
            { "경로 기록", "경로 그려", "경로기록", "record path" };
        private static readonly string[] kPathRecordStopKeywords =
            { "기록 끝", "기록 종료", "경로 끝", "stop recording" };
        private static readonly string[] kPathPlayKeywords =
            { "경로 따라", "경로를 따라", "경로따라", "이동해", "이동", "따라가",
              "follow path", "move along" };

        private static readonly string[] kFastKeywords = { "빠르", "빨리", "빨라", "fast", "quicker" };
        private static readonly string[] kSlowKeywords = { "느리", "느려", "천천히", "slow" };
        private static readonly string[] kBigKeywords = { "크게", "큰", "big", "larger" };
        private static readonly string[] kSmallKeywords = { "작게", "작은", "작아", "small" };
        private static readonly string[] kStopKeywords = { "멈춰", "멈추", "정지", "그만", "stop" };
        private static readonly string[] kPlayKeywords = { "재생", "play" };

        /// Interprets Korean/English keywords in the prompt and applies the
        /// matching preset combination to the selection (if any) or the
        /// active layer. Speed/size modifiers (빠르게/느리게/크게/작게,
        /// fast/slow/big/small) scale the affected rules by 1.5x per mention
        /// and compound on repeated prompts. With no preset keyword,
        /// modifiers adjust the target's existing rules. 멈춰/stop pauses and
        /// 재생/play resumes when no preset is mentioned.
        /// Returns the names of the presets applied (e.g. "Sway"), or
        /// "Pause"/"Play" for those commands; empty if nothing matched.
        public List<string> ApplyPromptText(string text)
        {
            var applied = new List<string>();
            if (string.IsNullOrWhiteSpace(text))
            {
                return applied;
            }
            string lower = text.ToLowerInvariant();

            // Path commands are detected (and blanked) first so e.g.
            // "경로 따라 이동해" cannot trigger preset keywords.
            string working = lower;
            bool pathRecordStop = ContainsAny(working, kPathRecordStopKeywords);
            if (pathRecordStop)
            {
                working = BlankKeywords(working, kPathRecordStopKeywords);
            }
            bool pathRecord = !pathRecordStop &&
                ContainsAny(working, kPathRecordKeywords);
            if (pathRecord)
            {
                working = BlankKeywords(working, kPathRecordKeywords);
            }
            bool pathPlay = !pathRecord && !pathRecordStop &&
                ContainsAny(working, kPathPlayKeywords);
            if (pathPlay)
            {
                working = BlankKeywords(working, kPathPlayKeywords);
            }
            bool hasPathAction = pathRecord || pathRecordStop || pathPlay;

            // Longest keywords first, blanking matches, so 돌아다니 (Orbit)
            // does not also trigger 돌 (Spin).
            var presets = new List<PromptAnimPreset>();
            foreach (var entry in kPresetKeywords
                         .OrderByDescending(k => k.Keyword.Length))
            {
                if (working.Contains(entry.Keyword))
                {
                    if (!presets.Contains(entry.Preset))
                    {
                        presets.Add(entry.Preset);
                    }
                    working = working.Replace(entry.Keyword, " ");
                }
            }

            float speedMul = Mathf.Pow(1.5f,
                CountKeywords(lower, kFastKeywords) - CountKeywords(lower, kSlowKeywords));
            float amplitudeMul = Mathf.Pow(1.5f,
                CountKeywords(lower, kBigKeywords) - CountKeywords(lower, kSmallKeywords));

            if (presets.Count == 0 && !hasPathAction)
            {
                if (ContainsAny(lower, kStopKeywords))
                {
                    Pause();
                    applied.Add("Pause");
                    return applied;
                }
                if (ContainsAny(lower, kPlayKeywords))
                {
                    Play();
                    applied.Add("Play");
                    return applied;
                }
                if (speedMul != 1f || amplitudeMul != 1f)
                {
                    foreach (var rule in RulesOnSelectionOrActiveLayer())
                    {
                        ScaleRule(rule, speedMul, amplitudeMul);
                        applied.Add(rule.Preset.ToString());
                    }
                    if (applied.Count > 0)
                    {
                        StateChanged?.Invoke();
                    }
                }
                return applied;
            }

            // Capture the target once so every preset lands on the same
            // selection/layer even if applying the first changes state.
            var selected = SelectedStrokes();
            int layerIndex = selected.Count == 0 ? ActiveLayerIndex() : -1;
            foreach (var preset in presets)
            {
                var rule = selected.Count > 0
                    ? ApplyPresetToStrokes(preset, selected, text)
                    : ApplyPresetToLayer(preset, layerIndex, text);
                if (rule != null)
                {
                    ScaleRule(rule, speedMul, amplitudeMul);
                    applied.Add(preset.ToString());
                }
            }
            if (pathRecordStop)
            {
                applied.Add(EndPathCapture() != null ? "PathFollow" : "PathNeeded");
            }
            else if (pathRecord)
            {
                applied.Add(BeginPathCapture() ? "PathRecording" : "PathNeeded");
            }
            else if (pathPlay)
            {
                if (HasPathRuleOnSelectionOrActiveLayer())
                {
                    Play();
                    applied.Add("PathFollow");
                }
                else
                {
                    // No recorded path for this target yet; the panel turns
                    // this token into guidance to record one first.
                    applied.Add("PathNeeded");
                }
            }
            if (applied.Count > 0)
            {
                StateChanged?.Invoke();
            }
            return applied;
        }

        private static string BlankKeywords(string text, string[] keywords)
        {
            foreach (var keyword in keywords)
            {
                text = text.Replace(keyword, " ");
            }
            return text;
        }

        private static void ScaleRule(PromptAnimationRule rule, float speedMul, float amplitudeMul)
        {
            rule.Speed = Mathf.Clamp(Sanitize(rule.Speed, 1f) * speedMul, kMinSpeed, kMaxSpeed);
            rule.Amplitude = Mathf.Clamp(
                Sanitize(rule.Amplitude, 1f) * amplitudeMul, kMinAmplitude, kMaxAmplitude);
        }

        private List<PromptAnimationRule> RulesOnSelectionOrActiveLayer()
        {
            var selected = SelectedStrokes();
            if (selected.Count > 0)
            {
                return m_Rules.Where(r =>
                    r.TargetType == PromptAnimTargetType.Strokes &&
                    m_Runtimes.TryGetValue(r, out var rt) &&
                    rt.BoundStrokes.Count == selected.Count &&
                    rt.BoundStrokes.All(selected.Contains)).ToList();
            }
            int layerIndex = ActiveLayerIndex();
            var canvas = layerIndex >= 0 ? CanvasByLayerIndex(layerIndex) : null;
            if (canvas == null)
            {
                return new List<PromptAnimationRule>();
            }
            return m_Rules.Where(r =>
                (r.TargetType == PromptAnimTargetType.Layer &&
                 m_Runtimes.TryGetValue(r, out var rt) && rt.Canvas == canvas) ||
                (r.TargetType == PromptAnimTargetType.Strokes &&
                 r.AppliedToLayer && r.LayerIndex == layerIndex)).ToList();
        }

        private static int CountKeywords(string text, string[] keywords)
        {
            int count = 0;
            foreach (var keyword in keywords)
            {
                int index = 0;
                while ((index = text.IndexOf(keyword, index, StringComparison.Ordinal)) >= 0)
                {
                    count++;
                    index += keyword.Length;
                }
            }
            return count;
        }

        private static bool ContainsAny(string text, string[] keywords)
        {
            return keywords.Any(text.Contains);
        }

        // ---- Animation ----

        private void LateUpdate()
        {
            if (!m_IsPlaying || m_Suspended || m_Rules.Count == 0)
            {
                return;
            }
            ApplyFrame(Time.deltaTime);
        }

        private void ApplyFrame(float deltaTime)
        {
            if (m_Rules.Count == 0)
            {
                return;
            }
            // BeatReact level: instant attack, exponential decay so pulses
            // read as beats instead of jitter. CurrentLevel01 is provided
            // by the audio work (0..1 mic level).
            float level = Mathf.Clamp01(
                Sanitize(AudioCaptureManager.CurrentLevel01, 0f));
            m_BeatLevel = Mathf.Max(level,
                m_BeatLevel * Mathf.Exp(-6f * Mathf.Max(deltaTime, 0f)));

            foreach (var rule in m_Rules)
            {
                var runtime = m_Runtimes[rule];
                float speed = Mathf.Clamp(Sanitize(rule.Speed, 1f), kMinSpeed, kMaxSpeed);
                runtime.Cycles += deltaTime * m_GlobalSpeed * speed *
                    BaseFrequency(rule.Preset);
                if (rule.Preset == PromptAnimPreset.PathFollow)
                {
                    AdvancePath(rule, runtime, deltaTime * m_GlobalSpeed * speed);
                }
            }
            ApplyLayerRules();
            ApplyStrokeRules();
        }

        private void ApplyLayerRules()
        {
            // Group by canvas so multiple presets on one layer compose into a
            // single offset pose instead of fighting over LocalPose.
            var byCanvas = new Dictionary<CanvasScript, List<PromptAnimationRule>>();
            foreach (var rule in m_Rules)
            {
                if (rule.TargetType != PromptAnimTargetType.Layer)
                {
                    continue;
                }
                var canvas = m_Runtimes[rule].Canvas;
                if (canvas == null)
                {
                    continue;
                }
                if (!byCanvas.TryGetValue(canvas, out var list))
                {
                    list = new List<PromptAnimationRule>();
                    byCanvas[canvas] = list;
                }
                list.Add(rule);
            }

            foreach (var pair in byCanvas)
            {
                var canvas = pair.Key;
                var state = EnsureLayerState(canvas);

                // If something else moved the layer since our last write
                // (user grabbed it, a command moved it), adopt that as the
                // new base instead of snapping back. When no offset is
                // written (paused/suspended), the current pose is the base.
                if (!state.OffsetWritten)
                {
                    if (!TrTransform.Approximately(canvas.LocalPose, state.BaseLocalPose))
                    {
                        state.BaseLocalPose = canvas.LocalPose;
                        foreach (var rule in pair.Value)
                        {
                            m_Runtimes[rule].HasCenter = false;
                        }
                    }
                }
                else if (!TrTransform.Approximately(
                             canvas.LocalPose, state.LastWrittenLocalPose))
                {
                    state.BaseLocalPose = state.LastOffset.inverse * canvas.LocalPose;
                    foreach (var rule in pair.Value)
                    {
                        m_Runtimes[rule].HasCenter = false;
                    }
                }

                var offset = TrTransform.identity;
                foreach (var rule in pair.Value)
                {
                    var runtime = m_Runtimes[rule];
                    EnsureLayerCenter(rule, runtime, canvas, state);
                    offset = ComputeOffset(rule, runtime, runtime.Center, runtime.Size,
                        index: 0, count: 1) * offset;
                }
                if (!offset.IsFinite())
                {
                    continue;
                }
                canvas.LocalPose = offset * state.BaseLocalPose;
                // Read back: the Pose setter clamps scale, and comparing
                // against the intended pose would look like an external move.
                state.LastWrittenLocalPose = canvas.LocalPose;
                state.LastOffset = offset;
                state.OffsetWritten = true;
            }
        }

        private void ApplyStrokeRules()
        {
            // Absolute transform and colour tint per stroke, composed
            // across rules.
            var desired = new Dictionary<Stroke, TrTransform>();
            var desiredTint = new Dictionary<Stroke, Color>();
            foreach (var rule in m_Rules)
            {
                if (rule.TargetType != PromptAnimTargetType.Strokes)
                {
                    continue;
                }
                var runtime = m_Runtimes[rule];
                int count = runtime.BoundStrokes.Count;
                for (int i = 0; i < count; i++)
                {
                    var stroke = runtime.BoundStrokes[i];
                    if (stroke == null)
                    {
                        continue;
                    }
                    var state = EnsureStrokeState(stroke);
                    RefreshStrokeTracking(stroke, state);
                    var offset = ComputeOffset(rule, runtime, state.Center, state.Size,
                        index: i, count: count);
                    desired[stroke] = desired.TryGetValue(stroke, out var existing)
                        ? offset * existing
                        : offset;
                    Color tint = ComputeTint(rule, runtime.Cycles, i, count);
                    if (tint != Color.white)
                    {
                        desiredTint[stroke] = desiredTint.TryGetValue(stroke, out var prev)
                            ? prev * tint
                            : tint;
                    }
                }
            }

            foreach (var pair in desired)
            {
                ApplyStrokeTransform(pair.Key, pair.Value);
            }
            foreach (var pair in desiredTint)
            {
                ApplyStrokeTint(pair.Key, pair.Value);
            }
            // Strokes whose tint rule was removed/changed restore to their
            // original colours.
            foreach (var pair in m_StrokeStates)
            {
                if (pair.Value.HasTint && !desiredTint.ContainsKey(pair.Key))
                {
                    RestoreStrokeColor(pair.Key, pair.Value);
                }
            }
        }

        /// Multiplies the stroke's vertex colours by tint (RGB and alpha),
        /// from a snapshot of the original colours. Quantised + throttled:
        /// rewriting a large stroke's colours every frame is the main cost
        /// of the colour presets, so updates land at most ~8x/sec and only
        /// when the tint visibly changed. Brushes whose shader ignores
        /// vertex colour/alpha will not show the tint (transform part of
        /// the preset still applies).
        private void ApplyStrokeTint(Stroke stroke, Color tint)
        {
            var state = EnsureStrokeState(stroke);
            tint = QuantizeTint(tint);
            if (state.HasTint && state.AppliedTint == tint)
            {
                return;
            }
            bool restoring = tint == Color.white;
            if (!restoring && state.HasTint &&
                Time.time - state.LastTintTime < 0.12f &&
                TintDistance(state.AppliedTint, tint) < 0.08f)
            {
                return;
            }
            if (stroke.m_Type != Stroke.Type.BatchedBrushStroke ||
                stroke.m_BatchSubset?.m_ParentBatch == null)
            {
                return;
            }
            var subset = stroke.m_BatchSubset;
            var geometry = subset.m_ParentBatch.Geometry;
            geometry.EnsureGeometryResident();
            var colors = geometry.m_Colors;
            if (colors == null || subset.m_VertLength <= 0 ||
                subset.m_StartVertIndex < 0 ||
                subset.m_StartVertIndex + subset.m_VertLength > colors.Count)
            {
                return;
            }
            if (state.OriginalColors == null ||
                state.OriginalColors.Length != subset.m_VertLength)
            {
                // Geometry was (re)built since the snapshot; current colours
                // are the originals again.
                state.OriginalColors = new Color32[subset.m_VertLength];
                colors.CopyTo(subset.m_StartVertIndex, state.OriginalColors, 0,
                    subset.m_VertLength);
                state.HasTint = false;
                state.AppliedTint = Color.white;
                if (restoring)
                {
                    return;
                }
            }
            for (int i = 0; i < subset.m_VertLength; i++)
            {
                Color32 original = state.OriginalColors[i];
                colors[subset.m_StartVertIndex + i] = new Color32(
                    ClampByte(original.r * tint.r),
                    ClampByte(original.g * tint.g),
                    ClampByte(original.b * tint.b),
                    ClampByte(original.a * tint.a));
            }
            subset.m_ParentBatch.DelayedUpdateMesh();
            state.AppliedTint = tint;
            state.HasTint = !restoring;
            state.LastTintTime = Time.time;
        }

        private void RestoreStrokeColor(Stroke stroke, StrokeState state)
        {
            if (!state.HasTint)
            {
                return;
            }
            state.HasTint = false;
            state.AppliedTint = Color.white;
            if (stroke == null || state.OriginalColors == null ||
                stroke.m_Type != Stroke.Type.BatchedBrushStroke ||
                stroke.m_BatchSubset?.m_ParentBatch == null)
            {
                return;
            }
            var subset = stroke.m_BatchSubset;
            if (subset.m_VertLength != state.OriginalColors.Length)
            {
                // Geometry rebuilt; its colours are already the originals.
                state.OriginalColors = null;
                return;
            }
            var geometry = subset.m_ParentBatch.Geometry;
            geometry.EnsureGeometryResident();
            var colors = geometry.m_Colors;
            if (colors == null || subset.m_StartVertIndex < 0 ||
                subset.m_StartVertIndex + subset.m_VertLength > colors.Count)
            {
                return;
            }
            for (int i = 0; i < subset.m_VertLength; i++)
            {
                colors[subset.m_StartVertIndex + i] = state.OriginalColors[i];
            }
            subset.m_ParentBatch.DelayedUpdateMesh();
        }

        private static Color QuantizeTint(Color tint)
        {
            const float kSteps = 32f;
            return new Color(
                Mathf.Round(Mathf.Clamp(tint.r, 0f, 2f) * kSteps) / kSteps,
                Mathf.Round(Mathf.Clamp(tint.g, 0f, 2f) * kSteps) / kSteps,
                Mathf.Round(Mathf.Clamp(tint.b, 0f, 2f) * kSteps) / kSteps,
                Mathf.Round(Mathf.Clamp01(tint.a) * kSteps) / kSteps);
        }

        private static float TintDistance(Color a, Color b)
        {
            return Mathf.Max(
                Mathf.Abs(a.r - b.r), Mathf.Abs(a.g - b.g),
                Mathf.Abs(a.b - b.b), Mathf.Abs(a.a - b.a));
        }

        private static byte ClampByte(float value)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(value), 0, 255);
        }

        private void ApplyStrokeTransform(Stroke stroke, TrTransform absolute)
        {
            var state = EnsureStrokeState(stroke);
            if (!absolute.IsFinite() || TrTransform.Approximately(absolute, state.Applied))
            {
                return;
            }
            // Incremental step from what is currently on the geometry.
            // Control points are deliberately not updated: the sketch data
            // stays at the base pose, so saving cannot bake the offset in.
            var delta = absolute * state.Applied.inverse;
            if (stroke.TransformGeometryInPlace(delta, updateControlPoints: false))
            {
                state.Applied = absolute;
            }
            else if (!state.WarnedNotBatched)
            {
                state.WarnedNotBatched = true;
                Debug.LogWarning(
                    "PromptAnimation: stroke is not batched geometry and cannot be " +
                    "animated in place; skipping it.");
            }
        }

        /// If the stroke changed canvas or geometry type, its geometry was
        /// rebuilt from control points (select/deselect, recreate), so any
        /// offset we had applied is gone and tracking starts over.
        private void RefreshStrokeTracking(Stroke stroke, StrokeState state)
        {
            var canvas = SafeCanvas(stroke);
            var points = stroke.m_ControlPoints;
            bool hasPoints = points != null && points.Length > 0;
            bool controlPointsChanged = hasPoints && state.HasControlPointSample &&
                (points[0].m_Pos != state.FirstControlPoint ||
                 points[points.Length - 1].m_Pos != state.LastControlPoint);
            if (state.LastCanvas != canvas || state.LastType != stroke.m_Type ||
                controlPointsChanged)
            {
                state.Applied = TrTransform.identity;
                state.HasCenter = false;
                state.LastCanvas = canvas;
                state.LastType = stroke.m_Type;
                // Rebuilt geometry carries original colours again.
                state.OriginalColors = null;
                state.HasTint = false;
                state.AppliedTint = Color.white;
            }
            if (hasPoints)
            {
                state.FirstControlPoint = points[0].m_Pos;
                state.LastControlPoint = points[points.Length - 1].m_Pos;
                state.HasControlPointSample = true;
            }
            if (!state.HasCenter)
            {
                ComputeStrokeCenter(stroke, state);
            }
        }

        private static void ComputeStrokeCenter(Stroke stroke, StrokeState state)
        {
            var points = stroke.m_ControlPoints;
            if (points == null || points.Length == 0)
            {
                state.Center = Vector3.zero;
                state.Size = 1f;
                state.HasCenter = true;
                return;
            }
            var bounds = new Bounds(points[0].m_Pos, Vector3.zero);
            for (int i = 1; i < points.Length; i++)
            {
                bounds.Encapsulate(points[i].m_Pos);
            }
            state.Center = bounds.center;
            state.Size = Mathf.Max(bounds.size.magnitude, 0.05f);
            state.HasCenter = true;
        }

        private void EnsureLayerCenter(
            PromptAnimationRule rule, RuleRuntime runtime, CanvasScript canvas, LayerState state)
        {
            if (runtime.HasCenter)
            {
                return;
            }
            // Canvas-space bounds of the layer's strokes. New strokes drawn
            // later join the layer rule automatically, but the centre stays
            // where it was first computed so the motion does not jump.
            var bounds = canvas.GetCanvasBoundingBox(onlyActive: true);
            if (bounds.size.sqrMagnitude > 1e-8f)
            {
                runtime.Center = state.BaseLocalPose * bounds.center;
                runtime.Size = Mathf.Max(
                    bounds.size.magnitude * Mathf.Abs(state.BaseLocalPose.scale), 0.05f);
                runtime.HasCenter = true;
            }
            else
            {
                // Empty layer: rotate/scale around the canvas origin for now
                // and retry next frame in case strokes appear.
                runtime.Center = state.BaseLocalPose.translation;
                runtime.Size = 1f;
            }
        }

        private static float BaseFrequency(PromptAnimPreset preset)
        {
            switch (preset)
            {
                case PromptAnimPreset.Sway: return 0.5f;
                case PromptAnimPreset.Float: return 0.4f;
                case PromptAnimPreset.Spin: return 0.125f; // 45 degrees/sec
                case PromptAnimPreset.Pulse: return 0.9f;
                case PromptAnimPreset.Orbit: return 0.25f;
                case PromptAnimPreset.Reveal: return 1f / 3f; // 3 sec period
                case PromptAnimPreset.Wave: return 0.6f;
                case PromptAnimPreset.Bounce: return 0.9f;
                case PromptAnimPreset.Pendulum: return 0.45f;
                case PromptAnimPreset.Jelly: return 1.1f;
                case PromptAnimPreset.ColorCycle: return 0.15f;
                case PromptAnimPreset.DrawReplay: return 1f / 4f; // 4 sec replay
                case PromptAnimPreset.ScatterGather: return 0.22f;
                case PromptAnimPreset.BeatReact: return 1f; // level-driven
                case PromptAnimPreset.SpiralUp: return 0.2f;
                case PromptAnimPreset.FigureEight: return 0.3f;
                case PromptAnimPreset.Zigzag: return 0.5f;
                case PromptAnimPreset.RollerCoaster: return 0.35f;
                case PromptAnimPreset.Wind: return 0.5f;
                case PromptAnimPreset.Quake: return 2.2f;
                case PromptAnimPreset.Breathe: return 0.18f;
                case PromptAnimPreset.Twist: return 0.4f;
                case PromptAnimPreset.Droplet: return 0.55f;
                case PromptAnimPreset.Shatter: return 0.25f;
                case PromptAnimPreset.Melt: return 0.16f;
                case PromptAnimPreset.Inflate: return 0.2f;
                case PromptAnimPreset.Fade: return 0.3f;
                case PromptAnimPreset.Blink: return 1.4f;
                case PromptAnimPreset.Afterimage: return 1.6f;
                case PromptAnimPreset.BurstIn: return 1f / 3f;
                case PromptAnimPreset.Vortex: return 0.3f;
                case PromptAnimPreset.Sparkle: return 0.9f;
                case PromptAnimPreset.PathFollow: return 0f; // distance-driven
                default: return 0.5f;
            }
        }

        /// Absolute offset transform for a preset, in the target's parent
        /// space (scene space for layers, canvas space for strokes).
        /// Translation amplitudes scale with the target's bounds size so
        /// motion reads at any sketch scale. index/count identify the
        /// stroke within a stroke rule for per-stroke phase (0/1 for whole
        /// layers). TrTransform only supports uniform scale, so squash
        /// effects (Jelly, Breathe, Melt, Droplet) are approximated with
        /// uniform scale plus rotation/translation.
        private TrTransform ComputeOffset(
            PromptAnimationRule rule, RuleRuntime runtime, Vector3 center, float size,
            int index, int count)
        {
            float amp = Mathf.Clamp(Sanitize(rule.Amplitude, 1f), kMinAmplitude, kMaxAmplitude);
            float t = runtime.Cycles + Sanitize(rule.Phase, 0f);
            float angle = t * Mathf.PI * 2f;
            float sin = Mathf.Sin(angle);
            float cos = Mathf.Cos(angle);
            float phase01 = t - Mathf.Floor(t);

            Vector3 translation = Vector3.zero;
            Quaternion rotation = Quaternion.identity;
            float scale = 1f;
            Vector3 pivot = center;

            switch (rule.Preset)
            {
                case PromptAnimPreset.Sway:
                    translation = new Vector3(sin * 0.05f * size * amp, 0f, 0f);
                    rotation = Quaternion.Euler(sin * 4f * amp, 0f, sin * 10f * amp);
                    break;
                case PromptAnimPreset.Float:
                    translation = new Vector3(0f, sin * 0.12f * size * amp, 0f);
                    rotation = Quaternion.Euler(0f, 0f, cos * 3f * amp);
                    break;
                case PromptAnimPreset.Spin:
                    // Amplitude acts as a rate multiplier here.
                    rotation = Quaternion.AngleAxis(t * 360f * amp, Vector3.up);
                    break;
                case PromptAnimPreset.Pulse:
                    scale = Mathf.Max(1f + 0.18f * amp * sin, 0.05f);
                    break;
                case PromptAnimPreset.Orbit:
                    float radius = 0.18f * size * amp;
                    translation = new Vector3(cos * radius, 0f, sin * radius);
                    break;
                case PromptAnimPreset.Reveal:
                    float grow = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(phase01 / 0.4f));
                    scale = Mathf.Lerp(kMinRevealScale, 1f, grow);
                    break;
                case PromptAnimPreset.Wave:
                    // Phase lag per stroke makes the wave travel across the
                    // stroke order; a whole layer just rides the wave.
                    float wave = Mathf.Sin(angle - index * 0.6f);
                    translation = new Vector3(0f, wave * 0.09f * size * amp, 0f);
                    rotation = Quaternion.Euler(0f, 0f,
                        Mathf.Cos(angle - index * 0.6f) * 5f * amp);
                    break;
                case PromptAnimPreset.Bounce:
                    float hop = Mathf.Abs(sin);
                    translation = new Vector3(0f, hop * 0.18f * size * amp, 0f);
                    // Squash at ground contact (uniform-scale approximation).
                    float contact = 1f - hop;
                    scale = 1f - 0.14f * amp * contact * contact;
                    rotation = Quaternion.Euler(0f, 0f, cos * 3f * amp);
                    break;
                case PromptAnimPreset.Pendulum:
                    pivot = center + new Vector3(0f, 0.55f * size, 0f);
                    rotation = Quaternion.Euler(0f, 0f, sin * 26f * amp);
                    break;
                case PromptAnimPreset.Jelly:
                    scale = Mathf.Max(1f + 0.2f * amp * sin, 0.05f);
                    translation = new Vector3(0f,
                        Mathf.Abs(cos) * 0.03f * size * amp, 0f);
                    rotation = Quaternion.Euler(cos * 4f * amp, 0f, cos * 6f * amp);
                    break;
                case PromptAnimPreset.ColorCycle:
                    // Colour does the work (ComputeTint); gentle scale so
                    // the preset still reads on colour-ignoring brushes.
                    scale = 1f + 0.05f * amp * sin;
                    break;
                case PromptAnimPreset.DrawReplay:
                {
                    // Strokes grow in one after another in bound order,
                    // hold, then the cycle restarts.
                    float start = count > 1 ? (float)index / count * 0.75f : 0f;
                    float local = Mathf.Clamp01((phase01 - start) / 0.18f);
                    float eased = Mathf.SmoothStep(0f, 1f, local);
                    scale = Mathf.Lerp(kMinRevealScale, 1f, eased);
                    break;
                }
                case PromptAnimPreset.ScatterGather:
                {
                    float envelope = 0.5f - 0.5f * cos; // 0 -> 1 -> 0
                    Vector3 dir = HashDirection(index, 11);
                    translation = dir * (envelope * 0.38f * size * amp);
                    rotation = Quaternion.AngleAxis(
                        envelope * 45f * amp, HashDirection(index, 23));
                    scale = 1f - 0.15f * amp * envelope;
                    break;
                }
                case PromptAnimPreset.BeatReact:
                    scale = 1f + 0.45f * amp * m_BeatLevel;
                    translation = new Vector3(0f,
                        m_BeatLevel * 0.05f * size * amp, 0f);
                    break;
                case PromptAnimPreset.SpiralUp:
                    translation = new Vector3(
                        cos * 0.13f * size * amp,
                        (phase01 - 0.5f) * 0.7f * size * amp,
                        sin * 0.13f * size * amp);
                    rotation = Quaternion.AngleAxis(t * 360f * amp, Vector3.up);
                    break;
                case PromptAnimPreset.FigureEight:
                    translation = new Vector3(
                        sin * 0.26f * size * amp,
                        Mathf.Sin(angle * 2f) * 0.13f * size * amp, 0f);
                    rotation = Quaternion.Euler(0f, 0f, cos * 6f * amp);
                    break;
                case PromptAnimPreset.Zigzag:
                {
                    float tri = Triangle(t);
                    translation = new Vector3(
                        tri * 0.26f * size * amp,
                        Mathf.Abs(Triangle(t * 2f)) * 0.07f * size * amp, 0f);
                    rotation = Quaternion.Euler(0f, 0f,
                        (Triangle(t + 0.01f) > tri ? -1f : 1f) * 9f * amp);
                    break;
                }
                case PromptAnimPreset.RollerCoaster:
                    translation = new Vector3(
                        sin * 0.3f * size * amp,
                        (0.5f - 0.5f * Mathf.Cos(angle * 2f)) * 0.2f * size * amp,
                        cos * 0.08f * size * amp);
                    rotation = Quaternion.Euler(
                        -Mathf.Cos(angle * 2f) * 14f * amp, 0f, cos * 18f * amp);
                    break;
                case PromptAnimPreset.Wind:
                {
                    float gust = Mathf.Sin(angle - index * 0.3f) +
                                 0.5f * Mathf.Sin(angle * 2.3f + 1.3f - index * 0.3f);
                    translation = new Vector3(
                        gust * 0.07f * size * amp,
                        Mathf.Sin(angle * 1.7f - index * 0.3f) * 0.02f * size * amp,
                        0f);
                    rotation = Quaternion.Euler(0f, 0f, gust * 6f * amp);
                    break;
                }
                case PromptAnimPreset.Quake:
                {
                    // Deterministic high-frequency jitter (no Random state,
                    // so pause/resume and save/load stay consistent).
                    float jx = Mathf.Sin(angle * 13.7f) + 0.6f * Mathf.Sin(angle * 7.3f + 1.7f);
                    float jy = Mathf.Sin(angle * 11.3f + 0.6f) + 0.6f * Mathf.Sin(angle * 5.9f);
                    translation = new Vector3(jx, jy, jx * 0.5f) * (0.022f * size * amp);
                    rotation = Quaternion.Euler(jy * 2.5f * amp, 0f, jx * 2.5f * amp);
                    break;
                }
                case PromptAnimPreset.Breathe:
                {
                    float breath = 0.5f - 0.5f * cos;
                    scale = 1f + 0.09f * amp * breath;
                    translation = new Vector3(0f, breath * 0.02f * size * amp, 0f);
                    break;
                }
                case PromptAnimPreset.Twist:
                    rotation = Quaternion.AngleAxis(sin * 42f * amp, Vector3.up);
                    scale = 1f + 0.05f * amp * Mathf.Sin(angle * 2f);
                    break;
                case PromptAnimPreset.Droplet:
                {
                    // Staggered fall with a small rebound per stroke.
                    float p = phase01 + index * 0.13f;
                    p -= Mathf.Floor(p);
                    float y;
                    if (p < 0.7f)
                    {
                        float f = p / 0.7f;
                        y = Mathf.Lerp(0.28f, -0.22f, f * f);
                        scale = 1f + 0.12f * amp * f;
                    }
                    else
                    {
                        float f = (p - 0.7f) / 0.3f;
                        y = -0.22f + Mathf.Sin(f * Mathf.PI) * 0.1f;
                        scale = 1f - 0.1f * amp * Mathf.Sin(f * Mathf.PI);
                    }
                    translation = new Vector3(0f, y * size * amp, 0f);
                    break;
                }
                case PromptAnimPreset.Shatter:
                {
                    float envelope;
                    if (phase01 < 0.15f)
                    {
                        envelope = Mathf.SmoothStep(0f, 1f, phase01 / 0.15f);
                    }
                    else if (phase01 < 0.7f)
                    {
                        envelope = 1f;
                    }
                    else
                    {
                        envelope = 1f - Mathf.SmoothStep(0f, 1f, (phase01 - 0.7f) / 0.3f);
                    }
                    translation = HashDirection(index, 37) *
                        (envelope * 0.52f * size * amp);
                    rotation = Quaternion.AngleAxis(
                        envelope * 95f * amp, HashDirection(index, 41));
                    scale = 1f - 0.22f * amp * envelope;
                    break;
                }
                case PromptAnimPreset.Melt:
                {
                    float sag = 0.5f - 0.5f * cos;
                    translation = new Vector3(0f, -sag * 0.24f * size * amp, 0f);
                    scale = Mathf.Max(1f - 0.26f * amp * sag, 0.05f);
                    rotation = Quaternion.Euler(0f, 0f, sin * 3f * amp * sag);
                    break;
                }
                case PromptAnimPreset.Inflate:
                {
                    float fill = 0.5f - 0.5f * cos;
                    scale = 1f + 0.55f * amp * fill;
                    translation = new Vector3(0f, fill * 0.06f * size * amp, 0f);
                    break;
                }
                case PromptAnimPreset.Fade:
                {
                    float visible = 0.5f + 0.5f * cos;
                    scale = 1f - 0.12f * amp * (1f - visible);
                    break;
                }
                case PromptAnimPreset.Blink:
                    scale = phase01 < 0.5f ? 1f : 1f - 0.08f * amp;
                    break;
                case PromptAnimPreset.Afterimage:
                    // No ghost copies exist, so this approximates a trail
                    // with fast positional oscillation + fading tint.
                    translation = new Vector3(
                        Mathf.Sin(angle * 3f) * 0.06f * size * amp,
                        Mathf.Cos(angle * 2f) * 0.02f * size * amp, 0f);
                    scale = 1f + 0.06f * amp * Mathf.Sin(angle * 3f + 1f);
                    break;
                case PromptAnimPreset.BurstIn:
                {
                    float eased = EaseOutBack(Mathf.Clamp01(phase01 / 0.35f));
                    float outro = phase01 > 0.9f
                        ? 1f - (phase01 - 0.9f) / 0.1f
                        : 1f;
                    scale = Mathf.Max(
                        Mathf.Lerp(kMinRevealScale, 1f, eased) * outro,
                        kMinRevealScale);
                    rotation = Quaternion.AngleAxis(
                        (1f - Mathf.Clamp01(eased)) * 160f * amp, Vector3.up);
                    break;
                }
                case PromptAnimPreset.Vortex:
                    translation = new Vector3(
                        cos * 0.16f * size * amp,
                        Mathf.Sin(angle * 2f) * 0.05f * size * amp,
                        sin * 0.16f * size * amp);
                    rotation = Quaternion.AngleAxis(t * 360f * amp, Vector3.up);
                    scale = 1f + 0.1f * amp * sin;
                    break;
                case PromptAnimPreset.Sparkle:
                {
                    float twinkle = Mathf.Pow(
                        0.5f + 0.5f * Mathf.Sin(angle + index * 2.4f), 3f);
                    scale = 1f + 0.28f * amp * twinkle;
                    break;
                }
                case PromptAnimPreset.PathFollow:
                {
                    SamplePath(rule, runtime, out Vector3 point, out Vector3 tangent);
                    translation = point;
                    if (rule.PathFaceDirection && tangent.sqrMagnitude > 1e-6f)
                    {
                        Vector3 dir = tangent.normalized;
                        float yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                        float pitch = -Mathf.Asin(Mathf.Clamp(dir.y, -1f, 1f)) *
                            Mathf.Rad2Deg;
                        rotation = Quaternion.Euler(pitch, yaw, 0f);
                    }
                    break;
                }
                default:
                    return TrTransform.identity;
            }

            // Rotate/scale about the pivot, then translate.
            return TrTransform.T(pivot) *
                TrTransform.TRS(translation, rotation, scale) *
                TrTransform.T(-pivot);
        }

        /// Vertex-colour tint for colour presets; white for the rest.
        /// Multiplied into the stroke's original colours, so ColorCycle on
        /// a coloured stroke tints rather than replaces its hue.
        private static Color ComputeTint(
            PromptAnimationRule rule, float cycles, int index, int count)
        {
            float amp = Mathf.Clamp(Sanitize(rule.Amplitude, 1f), kMinAmplitude, kMaxAmplitude);
            float t = cycles + Sanitize(rule.Phase, 0f);
            float angle = t * Mathf.PI * 2f;
            float phase01 = t - Mathf.Floor(t);
            switch (rule.Preset)
            {
                case PromptAnimPreset.ColorCycle:
                {
                    Color hue = Color.HSVToRGB(phase01, 0.85f, 1f);
                    // Amplitude blends between no tint and full hue tint.
                    float blend = Mathf.Clamp01(amp);
                    return new Color(
                        Mathf.Lerp(1f, hue.r * 1.6f, blend),
                        Mathf.Lerp(1f, hue.g * 1.6f, blend),
                        Mathf.Lerp(1f, hue.b * 1.6f, blend),
                        1f);
                }
                case PromptAnimPreset.Fade:
                {
                    float visible = 0.5f + 0.5f * Mathf.Cos(angle);
                    float v = Mathf.Lerp(1f, Mathf.Max(visible, 0.04f),
                        Mathf.Clamp01(amp));
                    return new Color(v, v, v, v);
                }
                case PromptAnimPreset.Blink:
                {
                    float v = phase01 < 0.5f ? 1f : 0.07f;
                    v = Mathf.Lerp(1f, v, Mathf.Clamp01(amp));
                    return new Color(v, v, v, v);
                }
                case PromptAnimPreset.Afterimage:
                {
                    float v = 0.55f + 0.45f * Mathf.Sin(angle * 3f);
                    v = Mathf.Lerp(1f, v, Mathf.Clamp01(amp));
                    return new Color(v, v, v, v);
                }
                case PromptAnimPreset.Sparkle:
                {
                    float twinkle = Mathf.Pow(
                        0.5f + 0.5f * Mathf.Sin(angle + index * 2.4f), 3f);
                    float v = 1f + 0.9f * amp * twinkle;
                    return new Color(v, v, v, 1f);
                }
                default:
                    return Color.white;
            }
        }

        private static float Triangle(float t)
        {
            float p = t - Mathf.Floor(t);
            return p < 0.5f ? p * 4f - 1f : 3f - p * 4f;
        }

        private static float EaseOutBack(float x)
        {
            const float kOvershoot = 1.70158f;
            float u = x - 1f;
            return 1f + (kOvershoot + 1f) * u * u * u + kOvershoot * u * u;
        }

        /// Deterministic pseudo-random unit direction per stroke index, so
        /// Scatter/Shatter layouts are stable across frames and sessions.
        private static Vector3 HashDirection(int index, int salt)
        {
            var v = new Vector3(
                Hash01(index, salt) * 2f - 1f,
                Hash01(index, salt + 101) * 2f - 1f,
                Hash01(index, salt + 202) * 2f - 1f);
            return v.sqrMagnitude > 1e-4f ? v.normalized : Vector3.right;
        }

        private static float Hash01(int index, int salt)
        {
            uint h = (uint)(index * 374761393 + salt * 668265263);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFFFF) / 16777215f;
        }

        // ---- Path playback ----

        private void AdvancePath(PromptAnimationRule rule, RuleRuntime runtime, float dt)
        {
            EnsurePathCache(rule, runtime);
            if (runtime.PathLength <= 1e-5f || dt <= 0f)
            {
                return;
            }
            float speed = Mathf.Clamp(Sanitize(rule.PathSpeed, 0.35f), 0.01f, 4f);
            float delta = dt * speed / runtime.PathLength;
            switch (rule.PathMode)
            {
                case PromptAnimPathMode.Once:
                    runtime.PathProgress = Mathf.Clamp01(runtime.PathProgress + delta);
                    break;
                case PromptAnimPathMode.PingPong:
                    runtime.PathProgress += delta * runtime.PathDirection;
                    if (runtime.PathProgress > 1f)
                    {
                        runtime.PathProgress = 2f - runtime.PathProgress;
                        runtime.PathDirection = -1f;
                    }
                    else if (runtime.PathProgress < 0f)
                    {
                        runtime.PathProgress = -runtime.PathProgress;
                        runtime.PathDirection = 1f;
                    }
                    runtime.PathProgress = Mathf.Clamp01(runtime.PathProgress);
                    break;
                default: // Loop: jump back to the start point.
                    runtime.PathProgress += delta;
                    runtime.PathProgress -= Mathf.Floor(runtime.PathProgress);
                    break;
            }
        }

        private static void EnsurePathCache(PromptAnimationRule rule, RuleRuntime runtime)
        {
            if (runtime.PathCacheSource == rule.PathPoints)
            {
                return;
            }
            runtime.PathCacheSource = rule.PathPoints;
            runtime.PathSampleFrame = -1;
            var points = rule.PathPoints;
            if (points == null || points.Length < 2)
            {
                runtime.PathCumulative = null;
                runtime.PathLength = 0f;
                return;
            }
            runtime.PathCumulative = new float[points.Length];
            float total = 0f;
            for (int i = 1; i < points.Length; i++)
            {
                total += Vector3.Distance(points[i - 1], points[i]);
                runtime.PathCumulative[i] = total;
            }
            runtime.PathLength = total;
        }

        /// Arc-length sample of the path at the runtime's progress.
        /// Cached per frame so stroke rules sample once, not per stroke.
        private static void SamplePath(
            PromptAnimationRule rule, RuleRuntime runtime,
            out Vector3 point, out Vector3 tangent)
        {
            EnsurePathCache(rule, runtime);
            var points = rule.PathPoints;
            if (points == null || points.Length < 2 || runtime.PathLength <= 1e-5f)
            {
                point = Vector3.zero;
                tangent = Vector3.forward;
                return;
            }
            if (runtime.PathSampleFrame == Time.frameCount &&
                runtime.PathSampleProgress == runtime.PathProgress)
            {
                point = runtime.PathSamplePoint;
                tangent = runtime.PathSampleTangent;
                return;
            }
            float distance = Mathf.Clamp01(runtime.PathProgress) * runtime.PathLength;
            int segment = 1;
            while (segment < points.Length - 1 &&
                   runtime.PathCumulative[segment] < distance)
            {
                segment++;
            }
            float segmentStart = runtime.PathCumulative[segment - 1];
            float segmentLength = runtime.PathCumulative[segment] - segmentStart;
            float f = segmentLength > 1e-6f
                ? Mathf.Clamp01((distance - segmentStart) / segmentLength)
                : 0f;
            point = Vector3.Lerp(points[segment - 1], points[segment], f);
            tangent = points[segment] - points[segment - 1];
            runtime.PathSampleFrame = Time.frameCount;
            runtime.PathSampleProgress = runtime.PathProgress;
            runtime.PathSamplePoint = point;
            runtime.PathSampleTangent = tangent;
        }



        private void RestoreAllOffsets()
        {
            foreach (var pair in m_LayerStates)
            {
                var canvas = pair.Key;
                var state = pair.Value;
                if (canvas != null && state.OffsetWritten)
                {
                    canvas.LocalPose = state.BaseLocalPose;
                }
                state.OffsetWritten = false;
                state.LastOffset = TrTransform.identity;
                state.LastWrittenLocalPose = state.BaseLocalPose;
            }
            foreach (var pair in m_StrokeStates)
            {
                RestoreStroke(pair.Key, pair.Value);
                RestoreStrokeColor(pair.Key, pair.Value);
            }
        }

        private static void RestoreStroke(Stroke stroke, StrokeState state)
        {
            if (stroke != null &&
                !TrTransform.Approximately(state.Applied, TrTransform.identity))
            {
                // Works even while the stroke is hidden (erased): the batch
                // transform does not check subset visibility.
                stroke.TransformGeometryInPlace(
                    state.Applied.inverse, updateControlPoints: false);
            }
            state.Applied = TrTransform.identity;
        }

        /// Immediately restores anything no longer covered by a rule (after
        /// removals), instead of waiting for the next frame.
        private void ReconcileNow()
        {
            var coveredCanvases = new HashSet<CanvasScript>();
            var coveredStrokes = new HashSet<Stroke>();
            foreach (var rule in m_Rules)
            {
                var runtime = m_Runtimes[rule];
                if (rule.TargetType == PromptAnimTargetType.Layer)
                {
                    if (runtime.Canvas != null)
                    {
                        coveredCanvases.Add(runtime.Canvas);
                    }
                }
                else
                {
                    foreach (var stroke in runtime.BoundStrokes)
                    {
                        coveredStrokes.Add(stroke);
                    }
                }
            }

            foreach (var canvas in m_LayerStates.Keys.ToList())
            {
                if (!coveredCanvases.Contains(canvas))
                {
                    var state = m_LayerStates[canvas];
                    if (canvas != null && state.OffsetWritten)
                    {
                        canvas.LocalPose = state.BaseLocalPose;
                    }
                    m_LayerStates.Remove(canvas);
                }
            }
            foreach (var stroke in m_StrokeStates.Keys.ToList())
            {
                if (!coveredStrokes.Contains(stroke))
                {
                    RestoreStroke(stroke, m_StrokeStates[stroke]);
                    RestoreStrokeColor(stroke, m_StrokeStates[stroke]);
                    m_StrokeStates.Remove(stroke);
                }
            }

            if (m_IsPlaying && !m_Suspended && m_Rules.Count > 0)
            {
                ApplyFrame(0f);
            }
        }

        private LayerState EnsureLayerState(CanvasScript canvas)
        {
            if (!m_LayerStates.TryGetValue(canvas, out var state))
            {
                state = new LayerState
                {
                    BaseLocalPose = canvas.LocalPose,
                    LastWrittenLocalPose = canvas.LocalPose,
                };
                m_LayerStates[canvas] = state;
            }
            return state;
        }

        private StrokeState EnsureStrokeState(Stroke stroke)
        {
            if (!m_StrokeStates.TryGetValue(stroke, out var state))
            {
                state = new StrokeState
                {
                    LastCanvas = SafeCanvas(stroke),
                    LastType = stroke.m_Type,
                };
                m_StrokeStates[stroke] = state;
            }
            return state;
        }

        private static CanvasScript SafeCanvas(Stroke stroke)
        {
            // Stroke.Canvas dereferences the batch subset / brush object,
            // which may be gone for uncreated or partially loaded strokes.
            switch (stroke.m_Type)
            {
                case Stroke.Type.BatchedBrushStroke:
                    return stroke.m_BatchSubset?.Canvas;
                case Stroke.Type.BrushStroke:
                    return stroke.m_Object?.GetComponent<BaseBrushScript>()?.Canvas;
                default:
                    return stroke.m_IntendedCanvas;
            }
        }

        private static float Sanitize(float value, float fallback)
        {
            return float.IsNaN(value) || float.IsInfinity(value) ? fallback : value;
        }

        // ---- Scene lookups ----

        private static List<CanvasScript> LayerCanvases()
        {
            // App.Scene throws if the app has not initialised yet; the
            // memory script existing is a good proxy for "scene is ready".
            if (SketchMemoryScript.m_Instance == null)
            {
                return new List<CanvasScript>();
            }
            return App.Scene.LayerCanvases.ToList();
        }

        private static CanvasScript CanvasByLayerIndex(int layerIndex)
        {
            var layers = LayerCanvases();
            return layerIndex >= 0 && layerIndex < layers.Count ? layers[layerIndex] : null;
        }

        private static int LayerIndexOfCanvas(CanvasScript canvas)
        {
            // Index into the LayerCanvases enumeration, which is the order
            // layers are saved in. (SceneScript.GetIndexOfCanvas counts
            // deleted layers, so it can disagree with the saved order.)
            return LayerCanvases().IndexOf(canvas);
        }

        private static int ActiveLayerIndex()
        {
            if (SketchMemoryScript.m_Instance == null)
            {
                return -1;
            }
            return LayerIndexOfCanvas(App.Scene.ActiveCanvas);
        }

        private static int LayerIndexOfStroke(Stroke stroke)
        {
            var canvas = SafeCanvas(stroke);
            if (canvas != null && SketchMemoryScript.m_Instance != null &&
                canvas == App.Scene.SelectionCanvas)
            {
                canvas = stroke.m_PreviousCanvas;
            }
            return canvas != null ? LayerIndexOfCanvas(canvas) : -1;
        }

        private static List<Stroke> SelectedStrokes()
        {
            if (SelectionManager.m_Instance == null)
            {
                return new List<Stroke>();
            }
            return SelectionManager.m_Instance.SelectedStrokes
                .Where(s => s != null).ToList();
        }

        private static List<Stroke> MemoryList()
        {
            if (SketchMemoryScript.m_Instance == null)
            {
                return new List<Stroke>();
            }
            return SketchMemoryScript.m_Instance.GetMemoryList.ToList();
        }

        private static int[] MemoryIndicesOf(List<Stroke> strokes)
        {
            var memory = MemoryList();
            var indexOf = new Dictionary<Stroke, int>();
            for (int i = 0; i < memory.Count; i++)
            {
                indexOf[memory[i]] = i;
            }
            return strokes
                .Where(indexOf.ContainsKey)
                .Select(s => indexOf[s])
                .OrderBy(i => i)
                .ToArray();
        }

        // ---- Save / load ----

        /// Builds the metadata DTO for saving and fixes up the layer
        /// transforms being saved so they hold base poses, never animation
        /// offsets. Called from SketchSnapshot.GetSketchMetadata().
        ///
        /// Stroke indices are remapped from memory-list order to saved-file
        /// order: the writer only writes strokes with enabled geometry
        /// (SketchWriter.EnumerateAdjustedSnapshots), so erased strokes
        /// would otherwise shift every index after them. On load, memory
        /// order matches file order, so the indices bind correctly.
        ///
        /// Returns null when there is nothing to save, and for
        /// selection-only saves, where stroke indices would not line up
        /// with the partial stroke list being written.
        public PromptAnimationMetadata PrepareMetadataForSave(
            bool selectedOnly, LayerMetadata[] layers)
        {
            ReconcileNow();
            foreach (var pair in m_StrokeStates)
            {
                RestoreStrokeColor(pair.Key, pair.Value);
            }

            if (layers != null)
            {
                foreach (var pair in m_LayerStates)
                {
                    if (!pair.Value.OffsetWritten || pair.Key == null)
                    {
                        continue;
                    }
                    int index = LayerIndexOfCanvas(pair.Key);
                    if (index >= 0 && index < layers.Length && layers[index] != null)
                    {
                        layers[index].Transform = pair.Value.BaseLocalPose;
                    }
                }
            }

            if (selectedOnly || m_Rules.Count == 0)
            {
                return null;
            }

            var memory = MemoryList();
            var memoryIndexOf = new Dictionary<Stroke, int>();
            var savedIndexOf = new Dictionary<Stroke, int>();
            int savedIndex = 0;
            for (int i = 0; i < memory.Count; i++)
            {
                memoryIndexOf[memory[i]] = i;
                if (memory[i].IsGeometryEnabled)
                {
                    savedIndexOf[memory[i]] = savedIndex++;
                }
            }

            var ruleMetadata = new List<PromptAnimationRuleMetadata>();
            foreach (var rule in m_Rules)
            {
                var runtime = m_Runtimes[rule];
                var dto = new PromptAnimationRuleMetadata
                {
                    TargetType = rule.TargetType.ToString(),
                    Preset = rule.Preset.ToString(),
                    Speed = Mathf.Clamp(Sanitize(rule.Speed, 1f), kMinSpeed, kMaxSpeed),
                    Amplitude = Mathf.Clamp(
                        Sanitize(rule.Amplitude, 1f), kMinAmplitude, kMaxAmplitude),
                    Phase = Sanitize(rule.Phase, 0f),
                    Prompt = rule.Prompt,
                    AppliedToLayer = rule.AppliedToLayer,
                };
                if (rule.Preset == PromptAnimPreset.PathFollow &&
                    rule.PathPoints != null && rule.PathPoints.Length >= 2)
                {
                    dto.PathMode = rule.PathMode.ToString();
                    dto.PathFaceDirection = rule.PathFaceDirection;
                    dto.PathSpeed = Mathf.Clamp(
                        Sanitize(rule.PathSpeed, 0.35f), 0.01f, 4f);
                    dto.PathPoints = new float[rule.PathPoints.Length * 3];
                    for (int i = 0; i < rule.PathPoints.Length; i++)
                    {
                        dto.PathPoints[i * 3] = rule.PathPoints[i].x;
                        dto.PathPoints[i * 3 + 1] = rule.PathPoints[i].y;
                        dto.PathPoints[i * 3 + 2] = rule.PathPoints[i].z;
                    }
                }
                if (rule.TargetType == PromptAnimTargetType.Layer)
                {
                    int index = runtime.Canvas != null
                        ? LayerIndexOfCanvas(runtime.Canvas)
                        : -1;
                    if (index < 0)
                    {
                        // Layer was deleted; its rule cannot be represented.
                        continue;
                    }
                    rule.LayerIndex = index;
                    dto.LayerIndex = index;
                }
                else
                {
                    // Refresh the rule's own indices from the bound objects,
                    // then write the saved-file indices into the DTO.
                    rule.StrokeIndices = runtime.BoundStrokes
                        .Where(memoryIndexOf.ContainsKey)
                        .Select(s => memoryIndexOf[s])
                        .OrderBy(i => i)
                        .ToArray();
                    dto.StrokeIndices = runtime.BoundStrokes
                        .Where(savedIndexOf.ContainsKey)
                        .Select(s => savedIndexOf[s])
                        .OrderBy(i => i)
                        .ToArray();
                    dto.LayerIndex = rule.LayerIndex;
                    if (dto.StrokeIndices.Length == 0)
                    {
                        continue;
                    }
                }
                ruleMetadata.Add(dto);
            }

            if (ruleMetadata.Count == 0)
            {
                return null;
            }
            return new PromptAnimationMetadata
            {
                GlobalSpeed = m_GlobalSpeed,
                Rules = ruleMetadata.ToArray(),
            };
        }

        /// Restores rules from loaded metadata and starts playing them.
        /// Existing rules are cleared first. Null/empty data just clears.
        /// Called from SaveLoadScript.Load() for non-additive loads only:
        /// additive loads collapse strokes onto a target layer, so saved
        /// layer/stroke indices would not map onto the imported strokes.
        public void RestoreFromMetadata(PromptAnimationMetadata data)
        {
            ClearAll();
            if (data?.Rules == null || data.Rules.Length == 0)
            {
                return;
            }
            m_GlobalSpeed = data.GlobalSpeed > 0f
                ? Mathf.Clamp(Sanitize(data.GlobalSpeed, 1f), 0f, kMaxGlobalSpeed)
                : 1f;

            var memory = MemoryList();
            foreach (var dto in data.Rules)
            {
                if (dto == null ||
                    !Enum.TryParse(dto.Preset, ignoreCase: true, out PromptAnimPreset preset) ||
                    preset == PromptAnimPreset.None ||
                    !Enum.TryParse(dto.TargetType, ignoreCase: true,
                        out PromptAnimTargetType targetType))
                {
                    continue;
                }
                var rule = new PromptAnimationRule
                {
                    TargetType = targetType,
                    LayerIndex = dto.LayerIndex,
                    Preset = preset,
                    Speed = Mathf.Clamp(Sanitize(dto.Speed, 1f), kMinSpeed, kMaxSpeed),
                    Amplitude = Mathf.Clamp(
                        Sanitize(dto.Amplitude, 1f), kMinAmplitude, kMaxAmplitude),
                    Phase = Sanitize(dto.Phase, 0f),
                    Prompt = dto.Prompt,
                    AppliedToLayer = dto.AppliedToLayer,
                };
                if (preset == PromptAnimPreset.PathFollow)
                {
                    if (dto.PathPoints == null || dto.PathPoints.Length < 6)
                    {
                        continue;
                    }
                    int pointCount = dto.PathPoints.Length / 3;
                    rule.PathPoints = new Vector3[pointCount];
                    for (int i = 0; i < pointCount; i++)
                    {
                        rule.PathPoints[i] = new Vector3(
                            Sanitize(dto.PathPoints[i * 3], 0f),
                            Sanitize(dto.PathPoints[i * 3 + 1], 0f),
                            Sanitize(dto.PathPoints[i * 3 + 2], 0f));
                    }
                    rule.PathMode = Enum.TryParse(dto.PathMode, ignoreCase: true,
                        out PromptAnimPathMode pathMode)
                        ? pathMode
                        : PromptAnimPathMode.Loop;
                    rule.PathFaceDirection = dto.PathFaceDirection;
                    rule.PathSpeed = dto.PathSpeed > 0f
                        ? Mathf.Clamp(Sanitize(dto.PathSpeed, 0.35f), 0.01f, 4f)
                        : 0.35f;
                }
                var runtime = new RuleRuntime();

                if (targetType == PromptAnimTargetType.Layer)
                {
                    var canvas = CanvasByLayerIndex(dto.LayerIndex);
                    if (canvas == null)
                    {
                        Debug.LogWarning(
                            $"PromptAnimation: saved layer index {dto.LayerIndex} " +
                            "does not exist; dropping rule.");
                        continue;
                    }
                    runtime.Canvas = canvas;
                    // The just-loaded pose is the base pose.
                    EnsureLayerState(canvas);
                }
                else
                {
                    var indices = (dto.StrokeIndices ?? Array.Empty<int>())
                        .Where(i => i >= 0 && i < memory.Count)
                        .Distinct()
                        .OrderBy(i => i)
                        .ToArray();
                    if (indices.Length == 0)
                    {
                        continue;
                    }
                    rule.StrokeIndices = indices;
                    runtime.BoundStrokes = indices.Select(i => memory[i]).ToList();
                }

                m_Rules.Add(rule);
                m_Runtimes[rule] = runtime;
            }

            if (m_Rules.Count > 0)
            {
                StartPlaying();
            }
            StateChanged?.Invoke();
        }
    }
}
