using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using HarmonyLib;
using Timberborn.BaseComponentSystem;
using Timberborn.BehaviorSystem;
using Timberborn.CharacterMovementSystem;
using Timberborn.Characters;
using Timberborn.EntitySystem;
using UnityEngine;

namespace TimberbornCityHeatMap
{
    // Live movement recorder. PathFollower.MoveAlongPath runs once per moving character per tick; a prefix keeps the
    // position before the move and a postfix adds the tick's seconds and metres to the map column the character ends in,
    // split walk / zipline / tube and by task group. Reads only: nothing here changes a game result.
    // Recording stays on while the mod is in use, map open or not: totals since loading, Tracking and City all read it.
    // Only the Record movement setting turns it off, and then the hooks are unpatched (ModStarter), so they cost nothing.
    internal static class Recorder
    {
        // A moving character's cached lookups (one dictionary lookup per move instead of five) and pending moves.
        internal sealed class Mover : MoveSlot
        {
            internal MovementAnimator Animator;
            // Deleted turns true before Unity destroys the object; GetComponent throws in between (0.3.0.7 run).
            internal EntityComponent Entity;
            internal Transform Transform;
            internal BehaviorManager Manager;
            internal bool ManagerRead;
            internal Behavior LastBehavior;
            internal int LastGroup;
            internal int Id;
            internal string Name;
        }

        internal static HeatGrid Grid;
        internal static LiveGrid Live;
        internal static string Error;
        internal static long Moves, ZeroDistanceMoves, ZiplineEntries, OffThreadCalls;

        private static AccessTools.FieldRef<PathFollower, Transform> _transformOf;
        private static AccessTools.FieldRef<PathFollower, MovementAnimator> _animatorOf;
        private static AccessTools.FieldRef<BehaviorManager, Behavior> _runningOf;
        internal static AccessTools.FieldRef<object, MovementAnimator> ZiplineAnimatorOf;
        internal static Type TubeVisitorType;
        // TubeVisitor has no animator field (1.1.2.9): it is a BaseComponent on the same entity, so ask the entity.
        internal static MovementAnimator TubeAnimatorOf(object visitor) => (visitor as BaseComponent)?.GetComponent<MovementAnimator>();
        internal static AccessTools.FieldRef<object, object> TubeCurrentOf;
        private static bool? _tubeReady;
        private static bool? _ready;
        private static int _mainThread;

        private static readonly Dictionary<MovementAnimator, Mover> Movers = new Dictionary<MovementAnimator, Mover>();
        // Same slots as Movers, for the sweep; removed together.
        private static readonly List<MoveSlot> MoverList = new List<MoveSlot>();
        private static readonly List<MoveSlot> Removed = new List<MoveSlot>();
        // Unity's == null: true once the character's entity is destroyed (death, a kit growing up into a new adult).
        // Deleted: the entity is being removed but the Unity object still lives for a few frames.
        private static readonly Func<MoveSlot, bool> Alive = s => s is Mover m && MoveBatch.Alive(m.Animator != null, m.Entity != null && m.Entity.Deleted);
        private static readonly Action<MoveSlot, Exception> SweepError = (s, e) =>
        {
            if (_sweepErrorLogged) return;
            _sweepErrorLogged = true;
            Log.Warning("dropped a held-back move after an error: " + e);
        };
        private static bool _sweepErrorLogged;
        private static readonly MoveSlot Unowned = new MoveSlot();
        private static readonly Action<MoveSlot> FlushMove = FlushTo;
        private static int _lastSweep;
        // Opt-in hook cost: launch with -cityHeatMapHookTiming; logged at unload as ms per real second.
        internal static readonly bool HookTiming = Array.IndexOf(Environment.GetCommandLineArgs(), "-cityHeatMapHookTiming") >= 0;
        internal static long HookTicks, HookCalls;
        private static float _startRealtime;
        private static readonly Dictionary<Type, int> Groups = new Dictionary<Type, int>();
        // Metres per character for the panel's top walkers. Id and name are looked up once per character, not per move.
        internal static readonly WalkerStats Walkers = new WalkerStats();
        private static readonly Dictionary<int, Transform> WalkerTransforms = new Dictionary<int, Transform>();
        private static int _nextWalkerId;

        internal static Type ZiplineVisitorType => AccessTools.TypeByName("Timberborn.ZiplineMovementSystem.ZiplineVisitor");

        // Compiled field getters, built once. A missing member leaves the recorder off with Error set.
        internal static bool Init()
        {
            if (_ready.HasValue) return _ready.Value;
            try
            {
                _transformOf = AccessTools.FieldRefAccess<PathFollower, Transform>("_transform");
                _animatorOf = AccessTools.FieldRefAccess<PathFollower, MovementAnimator>("_movementAnimator");
                _runningOf = AccessTools.FieldRefAccess<BehaviorManager, Behavior>("_runningBehavior");
                var visitor = ZiplineVisitorType ?? throw new TypeLoadException("ZiplineVisitor");
                ZiplineAnimatorOf = AccessTools.FieldRefAccess<MovementAnimator>(visitor, "_movementAnimator");
                _ready = true;
            }
            catch (Exception e)
            {
                Error = "recorder not installed: " + e.Message;
                Log.Warning(Error);
                _ready = false;
            }
            return _ready.Value;
        }

        // Optional tube hooks must never disable walking or zipline recording.
        internal static bool InitTube()
        {
            if (_tubeReady.HasValue) return _tubeReady.Value;
            try
            {
                if (!Init()) { _tubeReady = false; return false; }
                TubeVisitorType = AccessTools.TypeByName("Timberborn.TubeSystem.TubeVisitor");
                if (TubeVisitorType == null)
                {
                    Log.Info("tube hook skipped: TubeSystem not found");
                    _tubeReady = false;
                    return false;
                }
                TubeCurrentOf = AccessTools.FieldRefAccess<object>(TubeVisitorType, "_currentTube");
                if (AccessTools.Method(TubeVisitorType, "EnterTube") == null || AccessTools.Method(TubeVisitorType, "ExitTube") == null)
                    throw new MissingMethodException("TubeVisitor.EnterTube/ExitTube");
                _tubeReady = true;
            }
            catch (Exception e)
            {
                Log.Warning("tube hook skipped: " + e.Message);
                _tubeReady = false;
            }
            return _tubeReady.Value;
        }

        internal static void Start(HeatGrid grid, LiveGrid live)
        {
            Grid = grid;
            Live = live;
            Walkers.Clear();
            ResetCounters();
            _mainThread = Environment.CurrentManagedThreadId;
            _startRealtime = Time.realtimeSinceStartup;
            HookTicks = HookCalls = 0;
        }

        // Also used by the panel's Reset, so the unload summary covers the same period as the map.
        internal static void ResetCounters()
        {
            Moves = ZeroDistanceMoves = ZiplineEntries = OffThreadCalls = 0;
        }

        internal static void Stop()
        {
            FlushAll();
            Grid = null;
            Live = null;
            Movers.Clear();
            MoverList.Clear();
            Walkers.Clear();
            WalkerTransforms.Clear();
            // The next map starts its summary from zero even when Start is not reached.
            ResetCounters();
            HookTicks = HookCalls = 0;
        }

        // Camera target for a top-walker chip; false once the character is gone.
        internal static bool TryWalkerPosition(int id, out Vector3 p)
        {
            p = default;
            if (!WalkerTransforms.TryGetValue(id, out var t) || t == null) return false;
            p = t.position;
            return true;
        }

        // False (and counted) when called off the thread that loaded the map; such calls record nothing.
        internal static bool OnMainThread()
        {
            if (Environment.CurrentManagedThreadId == _mainThread) return true;
            Interlocked.Increment(ref OffThreadCalls);
            return false;
        }

        internal static Vector3 PositionBefore(PathFollower follower)
        {
            if (Grid == null || Environment.CurrentManagedThreadId != _mainThread) return new Vector3(float.NaN, 0, 0);
            var t = _transformOf(follower);
            return (object)t != null ? t.position : new Vector3(float.NaN, 0, 0);
        }

        // Cached per character; also called by the zipline and tube hooks to set the ride flags.
        internal static Mover MoverOf(MovementAnimator animator)
        {
            if (Movers.TryGetValue(animator, out var m)) return m;
            var character = animator.GetComponent<Character>();
            m = new Mover { Animator = animator, Entity = animator.GetComponent<EntityComponent>(), Id = ++_nextWalkerId, Name = character != null ? character.FirstName : null };
            Movers[animator] = m;
            MoverList.Add(m);
            return m;
        }

        internal static void Record(PathFollower follower, float seconds, Func<float> speed, Vector3 before)
        {
            var grid = Grid;
            if (grid == null || !OnMainThread() || float.IsNaN(before.x)) return;
            var t = _transformOf(follower);
            if ((object)t == null) return;
            var p = t.position;
            if (!grid.TryIndex(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.z), out var index)) return;
            var animator = _animatorOf(follower);
            var dx = p.x - before.x;
            var dy = p.y - before.y;
            var dz = p.z - before.z;
            var metres = (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (metres == 0f)
            {
                ZeroDistanceMoves++;
                if (HeatSettings.SpeedFallbackForMetres && speed != null) metres = speed() * seconds;
            }
            var height = Mathf.FloorToInt(p.y + 0.05f);
            Moves++;
            if ((object)animator == null)
            {
                MoveBatch.Add(Unowned, index, MoveKind.Walk, TaskGroups.Other, seconds, metres, dx, dz, height, FlushMove);
                MoveBatch.Flush(Unowned, FlushMove);
                return;
            }
            var m = MoverOf(animator);
            if ((object)m.Transform == null)
            {
                m.Transform = t;
                if (string.IsNullOrEmpty(m.Name)) m.Name = t.name;
                WalkerTransforms[m.Id] = t;
            }
            var kind = m.Zipline ? MoveKind.Zipline : m.Tube ? MoveKind.Tube : MoveKind.Walk;
            // The group feeds the task layers and the tracker; with both off, skip the behaviour lookup.
            var group = HeatSettings.On(Measure.Tasks) || HeatSettings.On(Measure.Tracking) ? GroupOf(m) : TaskGroups.Other;
            MoveBatch.Add(m, index, kind, group, seconds, metres, dx, dz, height, FlushMove);
            var frame = Time.frameCount;
            m.LastFrame = frame;
            // Characters that stopped keep up to MaxSeconds pending; a sweep about once a second records them.
            if (frame - _lastSweep >= 60) { _lastSweep = frame; Sweep(frame - 30); }
        }

        // The grid, live grid, walkers and tracker get the slot's summed moves on one tile.
        private static void FlushTo(MoveSlot s)
        {
            var grid = Grid;
            if (grid == null) return;
            if (s is Mover gone && gone.Animator == null) return;   // destroyed since the move: drop it
            grid.AddMove(s.Index, s.Kind, s.Seconds, s.Metres, HeatSettings.On(Measure.Tasks) ? s.Group : -1);
            if (HeatSettings.On(Measure.Live)) Live?.AddMove(s.Index, s.Kind, s.Seconds, s.Metres);
            grid.AddFlow(s.Index, s.Dx, s.Dz);
            // Ground level of the column for the world overlay (Unity y is map z); riders hang above it, so skip them.
            if (s.Kind == MoveKind.Walk) grid.SetHeight(s.Index, s.Height);
            if (s is Mover m)
            {
                Walkers.Add(m.Id, m.Name, s.Group, s.Metres);
                if (HeatSettings.On(Measure.Tracking)) CharacterTracker.Instance?.OnMove(m.Animator, m.Entity, s.Group, s.Seconds, s.Metres, s.Kind == MoveKind.Zipline);
            }
        }

        private static void Sweep(int olderThanFrame)
        {
            MoveBatch.Sweep(MoverList, olderThanFrame, Alive, FlushMove, Removed, SweepError);
            foreach (var s in Removed)
            {
                var m = (Mover)s;
                // Destroyed keys still match themselves (same instance id), so the removal finds them.
                if ((object)m.Animator != null) Movers.Remove(m.Animator);
                WalkerTransforms.Remove(m.Id);
            }
        }

        // Before anything reads totals at once (summary, export) and when recording stops.
        internal static void FlushAll() => Sweep(int.MaxValue);

        // Reset clears the grids: pending moves belong to the cleared period.
        internal static void DropPending()
        {
            foreach (var m in Movers.Values) m.Index = -1;
        }

        // After a repatch the ride hooks missed changes while off: count everyone as walking until the next change.
        internal static void ClearRides()
        {
            foreach (var m in Movers.Values) m.Zipline = m.Tube = false;
        }

        private static int GroupOf(Mover m)
        {
            if (!m.ManagerRead) { m.Manager = m.Animator.GetComponent<BehaviorManager>(); m.ManagerRead = true; }
            var behavior = (object)m.Manager == null ? null : _runningOf(m.Manager);
            if (behavior == null) return TaskGroups.Other;
            if (ReferenceEquals(behavior, m.LastBehavior)) return m.LastGroup;
            var type = behavior.GetType();
            if (!Groups.TryGetValue(type, out var group)) Groups[type] = group = TaskGroups.Classify(type.Name);
            m.LastBehavior = behavior;
            return m.LastGroup = group;
        }

        internal static string HookTimingReport()
        {
            var seconds = Time.realtimeSinceStartup - _startRealtime;
            var ms = HookTicks * 1000.0 / Stopwatch.Frequency;
            return $"MoveAlongPath hooks: {HookCalls} calls, {ms:0.#} ms total, {(seconds > 0 ? ms / seconds : 0):0.###} ms per real second, "
                + $"{(HookCalls > 0 ? ms * 1e6 / HookCalls : 0):0} ns per call over {seconds:0} s.";
        }

        internal static string Report()
        {
            FlushAll();
            var g = Grid;
            if (Error != null) return Error;
            if (g == null) return "no map loaded";
            var walkS = g.Total(HeatGrid.WalkSeconds);
            var zipS = g.Total(HeatGrid.ZiplineSeconds);
            var tubeS = g.Total(HeatGrid.TubeSeconds);
            return $"map {g.Width}x{g.Height}, moves {Moves}, walk {walkS:0.#} s {g.Total(HeatGrid.WalkMetres):0.#} m, zipline {zipS:0.#} s " +
                $"{g.Total(HeatGrid.ZiplineMetres):0.#} m, tube {tubeS:0.#} s {g.Total(HeatGrid.TubeMetres):0.#} m, zipline share {(walkS + zipS + tubeS > 0 ? zipS / (walkS + zipS + tubeS) : 0):0.###}, zipline entries {ZiplineEntries}, " +
                $"zero-distance moves {ZeroDistanceMoves}, off-thread calls {OffThreadCalls}, behaviour types {Groups.Count}";
        }
    }

    [HarmonyPatch(typeof(PathFollower), nameof(PathFollower.MoveAlongPath))]
    internal static class MoveAlongPathPatch
    {
        private static bool Prepare() => Recorder.Init();
        private static void Prefix(PathFollower __instance, out Vector3 __state)
        {
            if (!Recorder.HookTiming) { __state = Recorder.PositionBefore(__instance); return; }
            var start = Stopwatch.GetTimestamp();
            __state = Recorder.PositionBefore(__instance);
            Recorder.HookTicks += Stopwatch.GetTimestamp() - start;
        }

        private static void Postfix(PathFollower __instance, float tickDeltaTime, Func<float> movementSpeedProvider, Vector3 __state)
        {
            if (!Recorder.HookTiming) { Recorder.Record(__instance, tickDeltaTime, movementSpeedProvider, __state); return; }
            var start = Stopwatch.GetTimestamp();
            Recorder.Record(__instance, tickDeltaTime, movementSpeedProvider, __state);
            Recorder.HookTicks += Stopwatch.GetTimestamp() - start;
            Recorder.HookCalls++;
        }
    }

    [HarmonyPatch]
    internal static class ZiplineStatePatch
    {
        private static bool Prepare() => Recorder.Init();
        private static System.Reflection.MethodBase TargetMethod() => AccessTools.PropertySetter(Recorder.ZiplineVisitorType, "IsOnZipline");

        private static void Postfix(object __instance, bool value)
        {
            if (!Recorder.OnMainThread()) return;
            var animator = Recorder.ZiplineAnimatorOf(__instance);
            if (animator == null) return;
            Recorder.MoverOf(animator).Zipline = value;
        }
    }

    [HarmonyPatch]
    internal static class ZiplineEnterPatch
    {
        private static bool Prepare() => Recorder.Init();
        private static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(Recorder.ZiplineVisitorType, "EnterZipline", Type.EmptyTypes);
        private static void Postfix() => Recorder.ZiplineEntries++;
    }

    [HarmonyPatch]
    internal static class TubeEnterPatch
    {
        private static bool _logged;
        private static bool Prepare() => Recorder.InitTube();
        private static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(Recorder.TubeVisitorType, "EnterTube");

        private static void Postfix(object __instance)
        {
            try
            {
                if (!Recorder.OnMainThread()) return;
                var animator = Recorder.TubeAnimatorOf(__instance);
                if (animator == null) return;
                Recorder.MoverOf(animator).Tube = Recorder.TubeCurrentOf(__instance) != null;
            }
            catch (Exception e)
            {
                if (_logged) return;
                _logged = true;
                Log.Warning("tube enter hook failed: " + e.Message);
            }
        }
    }

    [HarmonyPatch]
    internal static class TubeExitPatch
    {
        private static bool _logged;
        private static bool Prepare() => Recorder.InitTube();
        private static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(Recorder.TubeVisitorType, "ExitTube");

        private static void Postfix(object __instance)
        {
            try
            {
                if (!Recorder.OnMainThread()) return;
                var animator = Recorder.TubeAnimatorOf(__instance);
                if (animator == null) return;
                Recorder.MoverOf(animator).Tube = Recorder.TubeCurrentOf(__instance) != null;
            }
            catch (Exception e)
            {
                if (_logged) return;
                _logged = true;
                Log.Warning("tube exit hook failed: " + e.Message);
            }
        }
    }

    public static class LiveHeat
    {
        public static ILiveHeat Current => Recorder.Live;
    }
}
