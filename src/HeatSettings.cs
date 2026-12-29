using System;

namespace TimberbornCityHeatMap
{
    // One switch per measure. Off stops the measure's work, not only its picture.
    public enum Measure { Record, Live, Rides, Slow, Roads, Tasks, Tracking, NeedTrips, CityTips, Coverage, Walking, Background, BackgroundCheck, ReuseCopy }

    // Options. Written by the optional Mod Settings page; defaults apply without Mod Settings.
    public static class HeatSettings
    {
        public const int MeasureCount = 14;
        // The measure each one needs on (-1: none). Need trips needs tracking; city tips need need trips.
        private static readonly int[] Parent = { -1, 0, 0, 0, 0, 0, 0, (int)Measure.Tracking, (int)Measure.NeedTrips, -1, -1, -1, (int)Measure.Background, -1 };
        // Background: map scans, decay and city lists run on a worker thread; off runs the same code on the main thread.
        // BackgroundCheck: every 30th background result is also computed on the main thread and compared. ReuseCopy: skip a map copy nothing changed.
        private static readonly bool[] Own = { true, true, true, true, true, true, true, true, true, true, true, true, true, true };
        private static readonly bool[] Effective = { true, true, true, true, true, true, true, true, true, true, true, true, true, true };

        // Every switch, in Measure order (the panel, Mod Settings and the Better Maps gear part list them so).
        public static readonly Measure[] Switches = (Measure[])Enum.GetValues(typeof(Measure));

        // The switch as set, whatever its parents say.
        public static bool IsSet(Measure m) => Own[(int)m];
        // On and every measure it needs on: the hot paths read this.
        public static bool On(Measure m) => Effective[(int)m];
        // Its parent chain is on, so its own switch can be changed (else greyed out).
        public static bool CanChange(Measure m) => Parent[(int)m] < 0 || Effective[Parent[(int)m]];
        public static Measure? ParentOf(Measure m) => Parent[(int)m] < 0 ? (Measure?)null : (Measure)Parent[(int)m];

        private static void Recompute()
        {
            // Parents come before children in the enum, so one pass is enough.
            for (var i = 0; i < MeasureCount; i++) Effective[i] = Own[i] && (Parent[i] < 0 || Effective[Parent[i]]);
        }

        public static bool RecordMovement => Own[(int)Measure.Record];
        // Game hours for recorded values to halve; 0 = off (values only grow until reset).
        public static int DecayHalfLifeHours { get; private set; }
        // Strength of the heat colour over world tiles, percent.
        public static int TileOpacity { get; private set; } = 60;
        // [H] If MoveAlongPath does not move the transform inside the call, measured metres stay 0. This fallback
        // counts movement speed x tick seconds instead. Off until a game run shows the measured metres are 0.
        public static bool SpeedFallbackForMetres { get; private set; }

        public static event Action Changed;

        public static void Set(bool recordMovement, int decayHalfLifeHours, int tileOpacity, bool speedFallbackForMetres = false, bool[] measures = null)
        {
            if (measures != null)
                for (var i = 0; i < MeasureCount && i < measures.Length; i++) Own[i] = measures[i];
            Own[(int)Measure.Record] = recordMovement;
            Recompute();
            DecayHalfLifeHours = Math.Max(0, Math.Min(240, decayHalfLifeHours));
            TileOpacity = Math.Max(10, Math.Min(100, tileOpacity));
            SpeedFallbackForMetres = speedFallbackForMetres;
            Changed?.Invoke();
        }

        // Raised only by the panel toggles below. The optional Mod Settings page listens and stores the new values,
        // so they persist like the settings themselves. Without Mod Settings they last until the game closes.
        public static event Action PanelToggled;

        public static void SetRecordMovement(bool on) => SetMeasure(Measure.Record, on);

        public static void SetMeasure(Measure m, bool on)
        {
            if (Own[(int)m] == on) return;
            Own[(int)m] = on;
            Recompute();
            Changed?.Invoke();
            PanelToggled?.Invoke();
        }

        // Copy of the switches as set, in Measure order (for the Mod Settings page).
        public static bool[] Measures() => (bool[])Own.Clone();

        public static void SetDecayHalfLife(int hours)
        {
            hours = Math.Max(0, Math.Min(240, hours));
            if (DecayHalfLifeHours == hours) return;
            DecayHalfLifeHours = hours;
            Changed?.Invoke();
            PanelToggled?.Invoke();
        }
    }

    public static class Log
    {
        public static Action<string> Sink = message => Console.WriteLine(message);
        public static void Info(string message) => Sink("[CityHeatMap] " + message);
        public static void Warning(string message) => Sink("[CityHeatMap] WARNING " + message);
    }
}
