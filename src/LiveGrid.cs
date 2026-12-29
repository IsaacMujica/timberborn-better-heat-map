using System;

namespace TimberbornCityHeatMap
{
    public interface ILiveHeat
    {
        int Width { get; }
        int Height { get; }
        int LayerCount { get; }
        string LayerId(int layer);
        int LayerIndex(string id);
        float Value(int layer, int x, int y);
        float Max(int layer);
        int Version { get; }
    }

    // Plain data, read and written on the game's main thread. Background jobs read a copy (CopyTo); decay runs on
    // arrays the main thread no longer writes until the pass is installed (BackgroundDecay).
    public sealed class LiveGrid : ILiveHeat
    {
        public const int Traffic = 0, Zipline = 1, Slow = 2, Tube = 3;
        public const float HalfLifeHours = 1f;

        public int Width { get; }
        public int Height { get; }
        public int LayerCount => 4;
        public int Version { get; private set; }
        public float WalkSpeed { get; private set; }
        public long Bytes => 4L * 4 * Width * Height;

        private float[] _walkSeconds, _walkMetres, _ziplineSeconds, _tubeSeconds;
        private readonly BackgroundDecay _decay;
        private float _maxTraffic, _maxZipline, _maxSlow, _maxTube;
        private int _slowVersion = -1;
        private LiveGrid _copiedFrom;

        public LiveGrid(int width, int height)
        {
            if (width <= 0 || height <= 0 || width > 4096 || height > 4096)
                throw new ArgumentOutOfRangeException(nameof(width), $"map size {width}x{height} out of range");
            Width = width;
            Height = height;
            _walkSeconds = new float[width * height];
            _walkMetres = new float[width * height];
            _ziplineSeconds = new float[width * height];
            _tubeSeconds = new float[width * height];
            _decay = new BackgroundDecay("live decay", () => new[] { _walkSeconds, _walkMetres, _ziplineSeconds, _tubeSeconds },
                InstallDecay, ScaleInPlace, e => AddMove(e.Index, (MoveKind)e.Kind, e.A, e.B));
        }

        public string LayerId(int layer) => layer switch
        {
            Traffic => "traffic",
            Zipline => "zipline",
            Slow => "slow",
            Tube => "tube",
            _ => null,
        };

        public int LayerIndex(string id)
        {
            for (var layer = 0; layer < LayerCount; layer++)
                if (string.Equals(id, LayerId(layer), StringComparison.Ordinal)) return layer;
            return -1;
        }

        public bool TryIndex(int x, int y, out int index)
        {
            if ((uint)x >= (uint)Width || (uint)y >= (uint)Height) { index = -1; return false; }
            index = x + Width * y;
            return true;
        }

        public void AddMove(int index, MoveKind kind, float seconds, float metres)
        {
            if (_decay.Busy && _decay.Record(new BackgroundDecay.Entry { Index = index, Kind = (byte)kind, A = seconds, B = metres })) return;
            Version++;
            if (kind == MoveKind.Tube)
            {
                var value = _tubeSeconds[index] += seconds;
                if (value > _maxTube) _maxTube = value;
            }
            else if (kind == MoveKind.Zipline)
            {
                var value = _ziplineSeconds[index] += seconds;
                if (value > _maxZipline) _maxZipline = value;
            }
            else
            {
                _walkSeconds[index] += seconds;
                _walkMetres[index] += metres;
            }
            var total = _walkSeconds[index] + _ziplineSeconds[index] + _tubeSeconds[index];
            if (total > _maxTraffic) _maxTraffic = total;
        }

        public void SetWalkSpeed(float metresPerSecond)
        {
            if (WalkSpeed == metresPerSecond) return;
            WalkSpeed = metresPerSecond;
            Version++;
        }

        public float Value(int layer, int x, int y) =>
            TryIndex(x, y, out var index) ? CellValue(layer, index) : 0f;

        private float CellValue(int layer, int index) => layer switch
        {
            Traffic => _walkSeconds[index] + _ziplineSeconds[index] + _tubeSeconds[index],
            Zipline => _ziplineSeconds[index],
            Tube => _tubeSeconds[index],
            Slow => WalkSpeed <= 0 ? 0f : Math.Max(0f, _walkSeconds[index] - _walkMetres[index] / WalkSpeed),
            _ => 0f,
        };

        public float Max(int layer)
        {
            switch (layer)
            {
                case Traffic: return _maxTraffic;
                case Zipline: return _maxZipline;
                case Tube: return _maxTube;
                case Slow:
                    // shortcut: O(cells) scan once per version, readers redraw at most every 0.5 s.
                    if (_slowVersion != Version)
                    {
                        _maxSlow = ScanMax(Slow);
                        _slowVersion = Version;
                    }
                    return _maxSlow;
                default: return 0f;
            }
        }

        // Full scan, for the tests' cross-check of the running maxima.
        public float ScanMax(int layer)
        {
            var max = 0f;
            for (var index = 0; index < _walkSeconds.Length; index++)
            {
                var value = CellValue(layer, index);
                if (value > max) max = value;
            }
            return max;
        }

        public static float DecayFactor(float elapsedHours) => HeatGrid.DecayFactor(elapsedHours, HalfLifeHours);

        // The main-thread pass. With a pass under way on the worker it is finished first, so order is kept.
        public void Decay(float elapsedHours)
        {
            var factor = DecayFactor(elapsedHours);
            if (factor >= 1f) return;
            _decay.Complete(int.MaxValue);
            ScaleInPlace(factor);
        }

        // Decay with the "Use background thread" switch: false while the previous pass still runs (try again later).
        public bool StartDecay(float elapsedHours)
        {
            var factor = DecayFactor(elapsedHours);
            return factor >= 1f || _decay.Start(factor);
        }

        public void PollDecay() => _decay.Poll();
        public void CompleteDecay(int timeoutMs) => _decay.Complete(timeoutMs);
        public bool Decaying => _decay.Busy;
        internal void WaitDecay() => _decay.Wait();

        private void ScaleInPlace(float factor)
        {
            Version++;
            for (var index = 0; index < _walkSeconds.Length; index++)
            {
                _walkSeconds[index] *= factor;
                _walkMetres[index] *= factor;
                _ziplineSeconds[index] *= factor;
                _tubeSeconds[index] *= factor;
            }
            _maxTraffic *= factor;
            _maxZipline *= factor;
            _maxTube *= factor;
        }

        private void InstallDecay(float[][] a, float factor)
        {
            _walkSeconds = a[0];
            _walkMetres = a[1];
            _ziplineSeconds = a[2];
            _tubeSeconds = a[3];
            Version++;
            _maxTraffic *= factor;
            _maxZipline *= factor;
            _maxTube *= factor;
        }

        // Main thread: a copy for background jobs (made when null or another size).
        public LiveGrid CopyTo(LiveGrid target, bool skipUnchanged = false)
        {
            if (target == null || target.Width != Width || target.Height != Height) target = new LiveGrid(Width, Height);
            // An unchanged version means unchanged arrays: only the scalars below are copied again.
            if (!skipUnchanged || target._copiedFrom != this || target.Version != Version)
            {
                Array.Copy(_walkSeconds, target._walkSeconds, _walkSeconds.Length);
                Array.Copy(_walkMetres, target._walkMetres, _walkMetres.Length);
                Array.Copy(_ziplineSeconds, target._ziplineSeconds, _ziplineSeconds.Length);
                Array.Copy(_tubeSeconds, target._tubeSeconds, _tubeSeconds.Length);
            }
            else HeatGrid.CopiesSkipped++;
            target._copiedFrom = this;
            target._maxTraffic = _maxTraffic;
            target._maxZipline = _maxZipline;
            target._maxTube = _maxTube;
            target._maxSlow = _maxSlow;
            target._slowVersion = _slowVersion == Version ? Version : -1;
            target.WalkSpeed = WalkSpeed;
            target.Version = Version;
            return target;
        }

        public void Clear()
        {
            _decay.Cancel();
            Array.Clear(_walkSeconds, 0, _walkSeconds.Length);
            Array.Clear(_walkMetres, 0, _walkMetres.Length);
            Array.Clear(_ziplineSeconds, 0, _ziplineSeconds.Length);
            Array.Clear(_tubeSeconds, 0, _tubeSeconds.Length);
            _maxTraffic = _maxZipline = _maxSlow = _maxTube = 0f;
            Version++;
        }
    }
}
