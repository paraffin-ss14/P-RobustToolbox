using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Robust.Server.Physics3D;

public sealed partial class UpperHull
{
    // Keep consecutive boxes in original order so equal-time contacts keep
    // the same tie breaker as a full scan, including after grid edits.
    private readonly record struct Section(int Begin, int End, int Deck);
    private readonly List<Section> _sections = new();
    private bool _canFilter;
    private static long _nativePairs;
    public static long NativePairBatches => Interlocked.Read(ref _nativePairs);

    private void IndexSections()
    {
        _sections.Clear();
        _canFilter = true;
        (int, int, int) previous = default;
        for (var i = 0; i < _boxes.Count; i++)
        {
            var b = _boxes[i];
            var deck = (int)MathF.Round((b.Center.Z - b.Size.Z * .5f + DeckLayout.Thickness) / DeckLayout.Height);
            // Beyond normal deck heights the Z contact tolerance may lose precision.
            if (deck is < 1 or > 128)
                _canFilter = false;
            var key = ((int)MathF.Floor(b.Center.X) >> 4, (int)MathF.Floor(b.Center.Y) >> 4, deck);
            if (i == 0 || previous != key || i - _sections[^1].Begin == 64)
                _sections.Add(new Section(i, i + 1, deck));
            else
                _sections[^1] = _sections[^1] with { End = i + 1 };
            previous = key;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Sweep(float MinX, float MinY, float MaxX, float MaxY, int Deck)
    {
        public bool Touches(in Sweep y) => Deck == y.Deck &&
            MinX <= y.MaxX && y.MinX <= MaxX && MinY <= y.MaxY && y.MinY <= MaxY;
    }

    private void Project(Pose p, Axes axes, float dt, Span<Sweep> result)
    {
        for (var i = 0; i < _sections.Count; i++)
        {
            var s = _sections[i];
            var low = new Vector2(float.PositiveInfinity);
            var high = new Vector2(float.NegativeInfinity);
            for (var j = s.Begin; j < s.End; j++)
            {
                var box = _boxes[j];
                var start = axes.Locate(box, p.Origin);
                var end = start + VelocityAt(p, start) * dt;
                var extent = new Vector2(axes.Width(box, Vector2.UnitX), axes.Width(box, Vector2.UnitY));
                low = Vector2.Min(low, Vector2.Min(start, end) - extent);
                high = Vector2.Max(high, Vector2.Max(start, end) + extent);
            }
            // Round outward even at large map coordinates.
            var padding = Vector2.Max(Vector2.Abs(low), Vector2.Abs(high)) * 2e-6f + new Vector2(.001f);
            low -= padding;
            high += padding;
            result[i] = new Sweep(low.X, low.Y, high.X, high.Y, s.Deck);
        }
    }

    private static unsafe void Filter(ReadOnlySpan<Sweep> a, ReadOnlySpan<Sweep> b, Span<byte> pairs)
    {
        var native = false;
        if (pairs.Length >= 256 && DeckLayout.RustSections.Active && DeckLayout.RustSections.HullFn != 0)
        {
            var fn = (delegate* unmanaged[Cdecl]<Sweep*,nuint,Sweep*,nuint,byte*,nuint,int>)DeckLayout.RustSections.HullFn;
            fixed (Sweep* x = a, y = b)
            fixed (byte* mask = pairs)
                native = fn(x, (nuint)a.Length, y, (nuint)b.Length, mask, (nuint)pairs.Length) == 0;
            if (native)
            {
                Interlocked.Increment(ref _nativePairs);
                if (!DeckLayout.RustSections.Verify)
                    return;
            }
        }

        for (var i = 0; i < a.Length; i++)
        for (var j = 0; j < b.Length; j++)
        {
            var k = i * b.Length + j;
            var value = (byte)(a[i].Touches(b[j]) ? 1 : 0);
            if (native && pairs[k] != value)
            {
                ServerBatch.RejectNativeResult();
                native = false;
            }
            pairs[k] = value;
        }
    }

    public static bool Contact(UpperHull a, Pose pa, UpperHull b, Pose pb, float dt, out Hit hit)
        => Query(a, pa, b, pb, dt, true, out hit);

    internal static bool Query(UpperHull a, Pose pa, UpperHull b, Pose pb, float dt, bool filter, out Hit hit)
    {
        hit = default;
        if (a.Count == 0 || b.Count == 0 || !float.IsFinite(dt) || dt < 0)
            return false;
        var reach = a.Radius + b.Radius +
            (VelocityAt(pa, pa.Origin) - VelocityAt(pb, pb.Origin)).Length() * dt;
        if (Vector2.DistanceSquared(pa.Origin, pb.Origin) > reach * reach)
            return false;

        var ra = Axes.From(pa.Yaw);
        var rb = Axes.From(pb.Yaw);
        var m = a._sections.Count;
        var n = b._sections.Count;
        if (!filter || !a._canFilter || !b._canFilter || (long)a.Count * b.Count < 64 || m * (long)n < 2)
            return Narrow(a, pa, ra, b, pb, rb, dt, default, default, default, out hit);

        var bounds = ArrayPool<Sweep>.Shared.Rent(m + n);
        byte[]? mask = null;
        try
        {
            var left = bounds.AsSpan(0, m);
            var right = bounds.AsSpan(m, n);
            a.Project(pa, ra, dt, left);
            b.Project(pb, rb, dt, right);
            // On very large vessels use bounds directly instead of renting a quadratic buffer.
            Span<byte> pairs = default;
            if ((long)m * n <= 262144)
            {
                mask = ArrayPool<byte>.Shared.Rent(m * n);
                pairs = mask.AsSpan(0, m * n);
                Filter(left, right, pairs);
            }
            return Narrow(a, pa, ra, b, pb, rb, dt, left, right, pairs, out hit);
        }
        finally
        {
            ArrayPool<Sweep>.Shared.Return(bounds);
            if (mask != null)
                ArrayPool<byte>.Shared.Return(mask);
        }
    }
}
