using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Server.Physics3D;

namespace Robust.Server;

/// <summary>Server-only snapshot math. ECS reads, writes and ordering stay in the caller.</summary>
public static partial class ServerBatch
{
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(Vector2 World, Vector2 Local);

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Distance(float Squared, float Chebyshev);

    private static long _ranks;
    private static long _samples;
    public static long Ranks => Interlocked.Read(ref _ranks);
    public static long Samples => Interlocked.Read(ref _samples);

    internal static unsafe void Rank(ReadOnlySpan<Point> points, Point eye, float scale, Span<Distance> output)
    {
        if (points.Length != output.Length || !float.IsFinite(scale) || scale <= 0)
            throw new ArgumentException("Expected a finite positive scale and matching lengths.");

        var native = false;
        if (points.Length is >= 16 and <= 4096 && DeckLayout.RustSections.Active)
        {
            var fn = (delegate* unmanaged[Cdecl]<Point*, nuint, Point*, float, Distance*, int>)DeckLayout.RustSections.RankFn;
            fixed (Point* input = points)
            fixed (Distance* result = output)
                native = fn(input, (nuint)points.Length, &eye, scale, result) == 0;
            if (native)
                Interlocked.Increment(ref _ranks);
            if (native && !DeckLayout.RustSections.Verify)
                return;
        }
        for (var i = 0; i < points.Length; i++)
        {
            var d = Vector2.Abs(eye.Local - points[i].Local);
            var expected = new Distance((eye.World - points[i].World).LengthSquared(), Math.Max(d.X, d.Y) / scale);
            if (native && output[i] != expected)
                DeckLayout.RustSections.Stop();
            output[i] = expected;
        }
    }

    /// <summary>Compute samples from independent mixtures. Input, remainder and output must not alias.</summary>
    public static unsafe void AirSamples(ReadOnlySpan<float> input, Span<float> kept, Span<float> removed,
        float ratio, float minimum)
    {
        if (kept.Length != input.Length || removed.Length != input.Length || input.Overlaps(kept) ||
            input.Overlaps(removed) || kept.Overlaps(removed) || !float.IsFinite(ratio) ||
            ratio is < 0 or > 1 || !float.IsFinite(minimum) || minimum < 0)
            throw new ArgumentException("Expected distinct buffers and a valid gas fraction.");

        var native = false;
        if (input.Length is >= 64 and <= 65536 && DeckLayout.RustSections.Active)
        {
            var fn = (delegate* unmanaged[Cdecl]<float*, float*, float*, nuint, float, float, int>)DeckLayout.RustSections.AirFn;
            fixed (float* src = input)
            fixed (float* dst = kept)
            fixed (float* output = removed)
                native = fn(src, dst, output, (nuint)input.Length, ratio, minimum) == 0;
            if (native)
                Interlocked.Increment(ref _samples);
            if (native && !DeckLayout.RustSections.Verify)
                return;
        }
        for (var i = 0; i < input.Length; i++)
        {
            var sample = input[i] * ratio;
            var rest = input[i] - sample;
            rest = rest >= minimum ? rest : 0;
            sample = sample >= minimum ? sample : 0;
            if (native && (kept[i] != rest || removed[i] != sample))
                DeckLayout.RustSections.Stop();
            kept[i] = rest;
            removed[i] = sample;
        }
    }
}
