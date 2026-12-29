using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace TimberbornCityHeatMap
{
    // Plain-data jobs on the thread pool, behind the "Use background thread" switch. A job reads only copies made on
    // the main thread and writes only its own result; no game or Unity object is touched off the main thread.
    public static class Background
    {
        // Moves on every reset and unload: results of jobs started before are dropped.
        public static int Generation { get; private set; }
        public static bool Enabled => HeatSettings.On(Measure.Background) && !Distrusted;

        // "Check background thread": every ShadowEvery-th worker run of a checked job is also computed on the main
        // thread from the same copies and compared. One mismatch turns the worker off until the game closes.
        public const int ShadowEvery = 30;
        internal static bool CheckOn => HeatSettings.On(Measure.BackgroundCheck);
        public static bool Distrusted { get; private set; }
        public static int ShadowChecks { get; private set; }
        public static int ShadowMismatches { get; private set; }

        // Main thread: one comparison; detail null means equal. False on a mismatch: the caller uses its main-thread result.
        public static bool Shadow(string job, string detail)
        {
            ShadowChecks++;
            if (detail == null) return true;
            ShadowMismatches++;
            Distrusted = true;
            Log.Warning($"background shadow mismatch in {job}: {detail}");
            return false;
        }

        public static string ShadowReport() => $"Background shadow checks: {ShadowChecks}, mismatches {ShadowMismatches}";

        // Unload: counts start again for the next map; a mismatch keeps the worker off for the whole game.
        public static void ClearShadowCounts() => ShadowChecks = ShadowMismatches = 0;

        // Tests.
        internal static void ResetShadow()
        {
            ClearShadowCounts();
            Distrusted = false;
        }

        private static readonly object Gate = new object();
        private static int _running;
        private static readonly Dictionary<string, JobStats> Stats = new Dictionary<string, JobStats>();
        // Real seconds with the switch off [0] and on [1], for the timing report.
        private static readonly double[] Seconds = new double[2];

        internal static JobStats StatsOf(string name)
        {
            if (!Stats.TryGetValue(name, out var s)) Stats[name] = s = new JobStats();
            return s;
        }

        public static void NewGeneration() { unchecked { Generation++; } }

        // Main thread, once a frame.
        public static void Tick(float realSeconds) => Seconds[Enabled ? 1 : 0] += realSeconds;

        internal static void Began() { lock (Gate) _running++; }

        internal static void Ended()
        {
            lock (Gate)
            {
                _running--;
                Monitor.PulseAll(Gate);
            }
        }

        public static int Running { get { lock (Gate) return _running; } }

        // Unload: drops every result from now on and waits at most timeoutMs for running jobs. Returns how many still run
        // (their results are dropped when they end; they only write their own buffers).
        public static int Shutdown(int timeoutMs = 100)
        {
            NewGeneration();
            var watch = Stopwatch.StartNew();
            lock (Gate)
            {
                while (_running > 0)
                {
                    var left = timeoutMs - (int)watch.ElapsedMilliseconds;
                    if (left <= 0 || !Monitor.Wait(Gate, left)) break;
                }
                return _running;
            }
        }

        // One line per job kind: main-thread ms per real second with the switch off and on.
        public static string TimingReport()
        {
            var b = new StringBuilder();
            b.Append(string.Format(CultureInfo.InvariantCulture, "Background jobs over {0:0} s off, {1:0} s on:", Seconds[0], Seconds[1]));
            foreach (var pair in Stats)
            {
                var s = pair.Value;
                b.Append('\n').Append(string.Format(CultureInfo.InvariantCulture,
                    "  {0}: off {1:0.###} ms per real second ({2} runs), on {3:0.###} ms per real second ({4} runs, {5} skipped while busy){6}",
                    pair.Key, PerSecond(s, 0), s.Runs[0], PerSecond(s, 1), s.Runs[1], s.Skipped, s.Failed ? ", failed: main thread" : string.Empty));
            }
            return b.ToString();
        }

        private static double PerSecond(JobStats s, int mode) =>
            Seconds[mode] > 0 ? s.Ticks[mode] * 1000.0 / Stopwatch.Frequency / Seconds[mode] : 0;

        // Tests.
        internal static void ResetStats()
        {
            Stats.Clear();
            Seconds[0] = Seconds[1] = 0;
        }
    }

    internal sealed class JobStats
    {
        public readonly long[] Ticks = new long[2];
        public readonly int[] Runs = new int[2];
        public int Skipped;
        // After one error on the worker this kind runs on the main thread until the game closes.
        public bool Failed;
    }

    // One kind of job, at most one in flight. Main thread: Start, then TryTake on later frames. With the switch off
    // (or after a failure) Start computes inline, so the result is there at once and the caller's path is the same.
    public sealed class BackgroundJob<T>
    {
        public string Name { get; }
        private readonly JobStats _stats;
        private readonly WaitCallback _callback;
        private Func<T> _compute;
        private T _result;
        private Exception _error;
        private bool _hasResult;
        private int _generation, _stamp;
        private volatile bool _running;
        private int _workerRuns;
        private bool _shadowRun;

        public BackgroundJob(string name)
        {
            Name = name;
            _stats = Background.StatsOf(name);
            _callback = Run;
        }

        public bool Running => _running;
        public bool Failed => _stats.Failed;
        // Results finished on the worker (not inline): a map's Version includes it so a paused game still redraws.
        public int Finished => _finished;
        private volatile int _finished;
        // True when the next Start will be a checked worker run (so the caller can make its main-thread result first).
        public bool ShadowNext => Background.Enabled && !_stats.Failed && Background.CheckOn && (_workerRuns + 1) % Background.ShadowEvery == 0;
        // The result TryTake gave last came from a checked worker run: compare it before use.
        public bool ShadowDue { get; private set; }

        // Main-thread time of this kind: wrap the snapshot, Start and the result's use with Begin and End.
        public long Begin() => Stopwatch.GetTimestamp();
        public void End(long begin) => _stats.Ticks[Background.Enabled ? 1 : 0] += Stopwatch.GetTimestamp() - begin;

        // False while the previous job still runs: skip this cycle, do not queue. A result not yet taken is replaced.
        public bool Start(Func<T> compute, int stamp)
        {
            if (_running) { _stats.Skipped++; return false; }
            _generation = Background.Generation;
            _stamp = stamp;
            _error = null;
            _result = default;
            _hasResult = false;
            if (!Background.Enabled || _stats.Failed)
            {
                _shadowRun = false;
                _stats.Runs[0]++;
                // Main-thread path: an exception reaches the caller exactly as before the worker existed.
                _result = compute();
                _hasResult = true;
                return true;
            }
            _stats.Runs[1]++;
            _workerRuns++;
            _shadowRun = Background.CheckOn && _workerRuns % Background.ShadowEvery == 0;
            _compute = compute;
            _running = true;
            Background.Began();
            ThreadPool.UnsafeQueueUserWorkItem(_callback, null);
            return true;
        }

        private void Run(object state)
        {
            try { _result = _compute(); }
            catch (Exception e) { _error = e; }
            finally
            {
                _compute = null;
                _hasResult = true;
                _finished++;
                // Volatile write: everything above is visible to the main thread once it reads Running false.
                _running = false;
                Background.Ended();
            }
        }

        // The finished result, once. False while running, with nothing new, after an error (logged once; this kind
        // then runs on the main thread) or when a reset or unload came after the start (stale, dropped).
        public bool TryTake(out T result, out int stamp)
        {
            ShadowDue = false;
            result = default;
            stamp = _stamp;
            if (_running || !_hasResult) return false;
            _hasResult = false;
            if (_error != null)
            {
                if (!_stats.Failed)
                {
                    _stats.Failed = true;
                    Log.Warning($"Background job {Name} failed; it runs on the game's thread from now on. {_error}");
                }
                _error = null;
                return false;
            }
            var value = _result;
            _result = default;
            if (_generation != Background.Generation) return false;
            result = value;
            ShadowDue = _shadowRun;
            return true;
        }

        // Tests: blocks until the running job ends.
        internal void Wait()
        {
            var spin = new SpinWait();
            while (_running) spin.SpinOnce();
        }
    }

    // A decay pass (every value times a factor) off the main thread, with exactly the main-thread result. The worker
    // writes scaled copies while the main thread keeps reading the unscaled arrays; adds that arrive meanwhile go to
    // a journal and are replayed on the scaled copies once they are installed, so every cell sees the same float
    // operations in the same order as "scale, then add". Owner: HeatGrid and LiveGrid, main thread only.
    public sealed class BackgroundDecay
    {
        public struct Entry
        {
            public int Index;
            public float A, B;
            public short Group;
            public byte Op, Kind;
        }

        public const int JournalCapacity = 1 << 15;
        private readonly BackgroundJob<float[][]> _job;
        private readonly Func<float[][]> _arrays;
        private readonly Action<float[][], float> _install;
        private readonly Action<float> _scaleInPlace;
        private readonly Action<Entry> _replay;
        private float[][] _back;
        private Entry[] _journal;
        private int _count, _ticket;

        public BackgroundDecay(string name, Func<float[][]> arrays, Action<float[][], float> install, Action<float> scaleInPlace, Action<Entry> replay)
        {
            _job = new BackgroundJob<float[][]>(name);
            _arrays = arrays;
            _install = install;
            _scaleInPlace = scaleInPlace;
            _replay = replay;
        }

        // A pass is under way: adds must go through Record.
        public bool Busy { get; private set; }
        public float Factor { get; private set; }

        // False while the previous pass still runs: try again on a later frame.
        public bool Start(float factor)
        {
            if (Busy || _job.Running) return false;
            var begin = _job.Begin();
            var front = _arrays();
            if (_back == null || _back.Length != front.Length) _back = new float[front.Length][];
            for (var k = 0; k < front.Length; k++)
                if (_back[k] == null || _back[k].Length != front[k].Length) _back[k] = new float[front[k].Length];
            if (_journal == null) _journal = new Entry[JournalCapacity];
            var back = _back;
            Busy = true;
            Factor = factor;
            _count = 0;
            _job.Start(() =>
            {
                for (var k = 0; k < front.Length; k++)
                {
                    float[] from = front[k], to = back[k];
                    for (var i = 0; i < from.Length; i++) to[i] = from[i] * factor;
                }
                return back;
            }, unchecked(++_ticket));
            Poll();   // with the switch off the pass ran inline: install it now
            _job.End(begin);
            return true;
        }

        // Main thread, every frame: installs a finished pass.
        public void Poll()
        {
            if (!Busy || _job.Running) return;
            var begin = _job.Begin();
            if (_job.TryTake(out var back, out var ticket) && ticket == _ticket
                && (!_job.ShadowDue || Background.Shadow(_job.Name, ScaledDiff(_arrays(), back, Factor))))
            {
                var old = _arrays();
                _install(back, Factor);
                _back = old;
            }
            else _scaleInPlace(Factor);   // failed, dropped or a shadow mismatch: the same pass on the main thread
            Finish();
            _job.End(begin);
        }

        // Hook path, while Busy: no allocation. A full journal finishes the pass on the main thread first.
        public bool Record(Entry entry)
        {
            if (_count < _journal.Length) { _journal[_count++] = entry; return true; }
            Abandon();
            return false;
        }

        // Clear or reset: drop the pass and the journal.
        public void Cancel()
        {
            if (!Busy) return;
            unchecked { _ticket++; }
            Busy = false;
            _count = 0;
        }

        // Unload: waits at most timeoutMs for the worker, else finishes on the main thread.
        public void Complete(int timeoutMs)
        {
            if (!Busy) return;
            var watch = Stopwatch.StartNew();
            var spin = new SpinWait();
            while (_job.Running && watch.ElapsedMilliseconds < timeoutMs) spin.SpinOnce();
            Poll();
            if (Busy) Abandon();
        }

        private void Abandon()
        {
            unchecked { _ticket++; }   // the worker's copies are dropped when it ends
            _scaleInPlace(Factor);
            Finish();
        }

        private void Finish()
        {
            Busy = false;
            var count = _count;
            _count = 0;
            for (var i = 0; i < count; i++) _replay(_journal[i]);
        }

        // Null when every value of `back` is exactly `front` times factor, as the main-thread pass gives. Adds wait in
        // the journal while a pass runs, so `front` still holds the values the worker read.
        internal static string ScaledDiff(float[][] front, float[][] back, float factor)
        {
            if (front.Length != back.Length) return $"{back.Length} arrays, expected {front.Length}";
            for (var k = 0; k < front.Length; k++)
            {
                if (front[k].Length != back[k].Length) return $"array {k} has {back[k].Length} values, expected {front[k].Length}";
                for (var i = 0; i < front[k].Length; i++)
                {
                    var want = (float)(front[k][i] * factor);
                    var got = back[k][i];
                    if (got != want && !(float.IsNaN(got) && float.IsNaN(want)))
                        return string.Format(CultureInfo.InvariantCulture, "array {0} cell {1}: {2:R} on the worker, {3:R} on the main thread", k, i, got, want);
                }
            }
            return null;
        }

        // Tests.
        internal void Wait() => _job.Wait();
    }
}
