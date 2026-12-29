using System;
using System.Collections.Generic;

namespace TimberbornCityHeatMap
{
    // One moving character's cached lookups and its pending, not yet recorded, moves on one tile. Plain data so the
    // per-move core below runs and is timed offline. Unity references live in Recorder's subclass.
    public class MoveSlot
    {
        public int Index = -1;
        public MoveKind Kind;
        public int Group;
        public float Seconds, Metres, Dx, Dz;
        public int Height;
        // Set by the zipline and tube hooks, read on every move (was two HashSet lookups).
        public bool Zipline, Tube;
        public int LastFrame;
        public bool Pending => Index >= 0;
    }

    // Moves on the same tile, kind and task group add up in the slot and reach the grids once, when the character
    // changes tile, kind or group, after MaxSeconds, or in a sweep. Seconds and metres totals stay the same; the
    // flow arrow gets the summed step, so a character turning inside one tile counts as one straight step there.
    public static class MoveBatch
    {
        public const float MaxSeconds = 1f;

        // Returns true when the slot's previous pending moves were handed to flush (before this move started a new one).
        public static bool Add(MoveSlot s, int index, MoveKind kind, int group, float seconds, float metres, float dx, float dz, int height, Action<MoveSlot> flush)
        {
            if (s.Index == index && s.Kind == kind && s.Group == group && s.Seconds < MaxSeconds)
            {
                s.Seconds += seconds;
                s.Metres += metres;
                s.Dx += dx;
                s.Dz += dz;
                s.Height = height;
                return false;
            }
            var flushed = s.Pending;
            if (flushed) flush(s);
            s.Index = index;
            s.Kind = kind;
            s.Group = group;
            s.Seconds = seconds;
            s.Metres = metres;
            s.Dx = dx;
            s.Dz = dz;
            s.Height = height;
            return flushed;
        }

        public static void Flush(MoveSlot s, Action<MoveSlot> flush)
        {
            if (!s.Pending) return;
            flush(s);
            s.Index = -1;
        }

        // A character counts only while its Unity object exists and its entity is not flagged deleted.
        public static bool Alive(bool objectAlive, bool entityDeleted) => objectAlive && !entityDeleted;

        // Flushes pending slots last moved at or before olderThanFrame. A slot whose character is gone (kit grown up,
        // death: alive false) or whose flush throws is dropped, never flushed, and goes to `removed` for the caller
        // to forget; the first error is reported. One bad slot must never stop the game tick (0.3.0.6 crash).
        public static void Sweep(List<MoveSlot> slots, int olderThanFrame, Func<MoveSlot, bool> alive, Action<MoveSlot> flush,
            List<MoveSlot> removed, Action<MoveSlot, Exception> onError)
        {
            removed.Clear();
            for (var i = slots.Count - 1; i >= 0; i--)
            {
                var s = slots[i];
                try
                {
                    if (!alive(s)) { s.Index = -1; removed.Add(s); }
                    else if (s.Pending && s.LastFrame <= olderThanFrame) Flush(s, flush);
                }
                catch (Exception e)
                {
                    s.Index = -1;
                    removed.Add(s);
                    onError(s, e);
                }
            }
            foreach (var s in removed) slots.Remove(s);
        }
    }

    // Patches applied only while something needs them: patch and unpatch run once per real change of state.
    public sealed class PatchSwitch
    {
        private readonly Action _patch, _unpatch;
        public bool On { get; private set; }
        public PatchSwitch(Action patch, Action unpatch) { _patch = patch; _unpatch = unpatch; }

        public void Set(bool on)
        {
            if (on == On) return;
            if (on) _patch(); else _unpatch();
            On = on;
        }
    }

    // Which hook sets the switches want: the walk hook with Record movement, the ride hooks with Ziplines and tubeways.
    public static class HookPlan
    {
        public static void Apply(PatchSwitch walk, PatchSwitch rides)
        {
            // Rides first off and last on: their hooks only set flags the walk hook reads.
            if (!HeatSettings.On(Measure.Rides)) rides.Set(false);
            walk.Set(HeatSettings.On(Measure.Record));
            rides.Set(HeatSettings.On(Measure.Rides));
        }
    }
}
