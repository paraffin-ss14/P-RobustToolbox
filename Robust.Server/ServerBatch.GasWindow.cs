using System;
using System.Threading;
using System.Threading.Tasks;
using Robust.Server.Physics3D;

namespace Robust.Server;

public static partial class ServerBatch
{
    private static long _batchCalls, _batchHits, _regions;
    public static long BatchCalls => Interlocked.Read(ref _batchCalls);
    public static long BatchHits => Interlocked.Read(ref _batchHits);
    public static long GasRegions => Interlocked.Read(ref _regions);

    // Independent snapshots only. No ECS object or writable mixture crosses a thread boundary.
    public sealed class GasWindow
    {
        private const int Capacity = 128;
        private readonly int _n;
        private readonly float[] _input, _output, _heat;
        private readonly int[] _divisor = new int[Capacity];
        private readonly Action<int> _calculate;
        private readonly ParallelOptions _options = new() { MaxDegreeOfParallelism = 4 };
        private int _rows, _failed;
        private float _minimum;

        public GasWindow(int width)
        {
            if (width is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(width));
            _n = width;
            _input = new float[Capacity * 2 * width];
            _output = new float[Capacity * (2 * width + 4)];
            _heat = new float[width];
            _calculate = RunRegion;
        }

        public void Reset() => _rows = 0;

        public int Add(ReadOnlySpan<float> a, ReadOnlySpan<float> b, int divisor)
        {
            if (_rows >= Capacity || divisor <= 0) return -1;
            var pair = _input.AsSpan(_rows * 2 * _n, 2 * _n);
            a[.._n].CopyTo(pair);
            b[.._n].CopyTo(pair[_n..]);
            _divisor[_rows] = divisor;
            return _rows++;
        }

        public void Compute(ReadOnlySpan<float> heat, float minimum, bool parallel)
        {
            if (!Native || _rows < 2)
            {
                Reset();
                return;
            }
            heat[.._n].CopyTo(_heat);
            _minimum = minimum;
            _failed = 0;
            if (parallel && _rows >= 64 && Environment.ProcessorCount > 1)
            {
                var parts = (_rows + 31) / 32;
                Parallel.For(0, parts, _options, _calculate);
                Interlocked.Add(ref _regions, parts);
            }
            else
                Calculate(0, _rows);

            if (_failed != 0) Reset();
        }

        private void RunRegion(int part) => Calculate(part * 32, Math.Min(_rows - part * 32, 32));

        private unsafe void Calculate(int start, int count)
        {
            var fn = (delegate* unmanaged[Cdecl]<float*,float*,int*,nuint,nuint,float,float*,int>)
                DeckLayout.RustSections.BatchFn;
            fixed (float* input = _input, output = _output, heat = _heat)
            fixed (int* divisors = _divisor)
                if (fn(input + 2*_n*start, heat, divisors + start, (nuint)_n, (nuint)count,
                       _minimum, output + (2*_n+4)*start) != 0)
                    Interlocked.Exchange(ref _failed, 1);
            Interlocked.Increment(ref _batchCalls);
        }

        // LINDA visits tiles in a strict order. If an earlier transfer or reaction
        // changed either side, discard the preview and do the normal calculation.
        public bool TryCommit(int row, Span<float> a, Span<float> b, int divisor,
            bool fixedA, bool fixedB, bool thermal, out Flux flux)
        {
            flux = default;
            if ((uint)row >= _rows || _divisor[row] != divisor || !Native || a.Overlaps(b)) return false;
            var src = _input.AsSpan(2*_n*row, 2*_n);
            if (!a.SequenceEqual(src[.._n]) || !b.SequenceEqual(src[_n..])) return false;
            var result = _output.AsSpan((2*_n+4)*row, 2*_n+4);
            var expected = new Flux(result[^4], result[^3], thermal ? result[^2] : 0, thermal ? result[^1] : 0);
            if (Verify)
            {
                flux = ShareGas(a, b, _heat, divisor, _minimum, fixedA, fixedB, thermal);
                if (expected != flux || !fixedA && !a.SequenceEqual(result[.._n]) ||
                    !fixedB && !b.SequenceEqual(result.Slice(_n,_n)))
                    RejectNativeResult();
            }
            else
            {
                if (!fixedA) result[.._n].CopyTo(a);
                if (!fixedB) result.Slice(_n,_n).CopyTo(b);
                flux = expected;
                Interlocked.Increment(ref _shareCalls);
            }
            Interlocked.Increment(ref _batchHits);
            return true;
        }
    }
}
