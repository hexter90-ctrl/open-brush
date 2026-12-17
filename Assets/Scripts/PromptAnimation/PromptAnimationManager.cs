// Prompt-driven sketch animation (v3 core).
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
    public enum PromptAnimPreset
    {
        None,
        Sway,
        Float,
        Spin,
        Pulse,
        Orbit,
        Reveal,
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

        /// Fired when rules, play state or global speed change. For UI refresh.
        public event Action StateChanged;

        public bool IsPlaying => m_IsPlaying;
        public float GlobalSpeed => m_GlobalSpeed;
        public IReadOnlyList<PromptAnimationRule> Rules => m_Rules;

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
                r.TargetType == PromptAnimTargetType.Layer &&
                r.Preset == preset &&
                m_Runtimes.TryGetValue(r, out var rt) && rt.Canvas == canvas);
        }

        // ---- Prompt text ----

        private static readonly (string Keyword, PromptAnimPreset Preset)[] kPresetKeywords =
        {
            ("흔들", PromptAnimPreset.Sway), ("바람", PromptAnimPreset.Sway),
            ("살랑", PromptAnimPreset.Sway), ("sway", PromptAnimPreset.Sway),
            ("wind", PromptAnimPreset.Sway),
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
            ("beat", PromptAnimPreset.Pulse),
            ("궤도", PromptAnimPreset.Orbit), ("돌아다", PromptAnimPreset.Orbit),
            ("공전", PromptAnimPreset.Orbit), ("맴돌", PromptAnimPreset.Orbit),
            ("orbit", PromptAnimPreset.Orbit), ("circle", PromptAnimPreset.Orbit),
            ("등장", PromptAnimPreset.Reveal), ("나타나", PromptAnimPreset.Reveal),
            ("생겨", PromptAnimPreset.Reveal), ("reveal", PromptAnimPreset.Reveal),
            ("appear", PromptAnimPreset.Reveal),
        };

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

            // Longest keywords first, blanking matches, so 돌아다니 (Orbit)
            // does not also trigger 돌 (Spin).
            string working = lower;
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

            if (presets.Count == 0)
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
            if (applied.Count > 0)
            {
                StateChanged?.Invoke();
            }
            return applied;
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
                r.TargetType == PromptAnimTargetType.Layer &&
                m_Runtimes.TryGetValue(r, out var rt) && rt.Canvas == canvas).ToList();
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
            foreach (var rule in m_Rules)
            {
                var runtime = m_Runtimes[rule];
                runtime.Cycles += deltaTime * m_GlobalSpeed *
                    Mathf.Clamp(Sanitize(rule.Speed, 1f), kMinSpeed, kMaxSpeed) *
                    BaseFrequency(rule.Preset);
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
                    offset = ComputeOffset(rule, runtime.Cycles, runtime.Center, runtime.Size) *
                        offset;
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
            // Absolute transform per stroke, composed across rules.
            var desired = new Dictionary<Stroke, TrTransform>();
            foreach (var rule in m_Rules)
            {
                if (rule.TargetType != PromptAnimTargetType.Strokes)
                {
                    continue;
                }
                var runtime = m_Runtimes[rule];
                foreach (var stroke in runtime.BoundStrokes)
                {
                    if (stroke == null)
                    {
                        continue;
                    }
                    var state = EnsureStrokeState(stroke);
                    RefreshStrokeTracking(stroke, state);
                    var offset = ComputeOffset(rule, runtime.Cycles, state.Center, state.Size);
                    desired[stroke] = desired.TryGetValue(stroke, out var existing)
                        ? offset * existing
                        : offset;
                }
            }

            foreach (var pair in desired)
            {
                ApplyStrokeTransform(pair.Key, pair.Value);
            }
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
                default: return 0.5f;
            }
        }

        /// Absolute offset transform for a preset at the given cycle count,
        /// in the target's parent space (scene space for layers, canvas
        /// space for strokes). Translation amplitudes scale with the
        /// target's bounds size so motion reads at any sketch scale.
        private static TrTransform ComputeOffset(
            PromptAnimationRule rule, float cycles, Vector3 center, float size)
        {
            float amp = Mathf.Clamp(Sanitize(rule.Amplitude, 1f), kMinAmplitude, kMaxAmplitude);
            float angle = (cycles + Sanitize(rule.Phase, 0f)) * Mathf.PI * 2f;
            float sin = Mathf.Sin(angle);
            float cos = Mathf.Cos(angle);

            Vector3 translation = Vector3.zero;
            Quaternion rotation = Quaternion.identity;
            float scale = 1f;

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
                    rotation = Quaternion.AngleAxis(
                        (cycles + Sanitize(rule.Phase, 0f)) * 360f * amp, Vector3.up);
                    break;
                case PromptAnimPreset.Pulse:
                    scale = Mathf.Max(1f + 0.18f * amp * sin, 0.05f);
                    break;
                case PromptAnimPreset.Orbit:
                    float radius = 0.18f * size * amp;
                    translation = new Vector3(cos * radius, 0f, sin * radius);
                    break;
                case PromptAnimPreset.Reveal:
                    float phase = cycles + Sanitize(rule.Phase, 0f);
                    float t = phase - Mathf.Floor(phase);
                    float grow = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / 0.4f));
                    scale = Mathf.Lerp(kMinRevealScale, 1f, grow);
                    break;
                default:
                    return TrTransform.identity;
            }

            // Rotate/scale about the centre, then translate.
            return TrTransform.T(center) *
                TrTransform.TRS(translation, rotation, scale) *
                TrTransform.T(-center);
        }

        // ---- Restoring / reconciling ----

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
                };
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
                };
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
