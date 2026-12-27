using System;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Server.Physics3D;

namespace Robust.Server;

public static partial class ServerBatch
{
    public const int MaxGraphNodes = 4096;
    public const int MaxGraphEdges = 65536;
    private static long _pathCalls;
    private static long _shareCalls;
    public static long PathCalls => Interlocked.Read(ref _pathCalls);
    public static long ShareCalls => Interlocked.Read(ref _shareCalls);
    public static bool Native => DeckLayout.RustSections.Active;
    public static bool Verify => Native && DeckLayout.RustSections.Verify;
    public static void RejectNativeResult() => DeckLayout.RustSections.Stop();

    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Node(float X, float Y, int EdgeEnd);
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Edge(int To, float Cost);

    // Non-positive values cause the game to use its managed search.
    public static unsafe int FindPath(ReadOnlySpan<Node> nodes, ReadOnlySpan<Edge> edges, int start, int end,
        Span<int> route, float x = 0, float y = 0, float radius = 0)
    {
        if (!Native || nodes.Length is 0 or > MaxGraphNodes || edges.Length is 0 or > MaxGraphEdges ||
            (uint)start >= nodes.Length || (uint)end >= nodes.Length || route.Length < nodes.Length ||
            MemoryMarshal.AsBytes(nodes).Overlaps(MemoryMarshal.AsBytes(route)) ||
            MemoryMarshal.AsBytes(edges).Overlaps(MemoryMarshal.AsBytes(route)))
            return -1;
        var fn = (delegate* unmanaged[Cdecl]<Node*,nuint,Edge*,nuint,int,int,float,float,float,int*,int>)DeckLayout.RustSections.PathFn;
        int length;
        fixed (Node* n = nodes)
        fixed (Edge* e = edges)
        fixed (int* r = route)
            length = fn(n, (nuint)nodes.Length, e, (nuint)edges.Length, start, end, x, y, radius, r);
        Interlocked.Increment(ref _pathCalls);
        if (length <= 0)
            return length;
        if (length > nodes.Length || route[0] != start || radius <= 0 && route[length-1] != end)
        {
            RejectNativeResult();
            return -1;
        }
        foreach (var id in route[..length])
        {
            if ((uint)id >= nodes.Length)
            {
                RejectNativeResult();
                return -1;
            }
        }
        return length;
    }

    public readonly record struct Flux(float Net, float Absolute, float ToSecond, float ToFirst);

    // Original SS14 LINDA ordering, including trace-gas thresholds and immutable map air.
    public static unsafe Flux ShareGas(Span<float> a, Span<float> b, ReadOnlySpan<float> heat, int divisor,
        float minimum, bool fixedA, bool fixedB, bool thermal)
    {
        var n = a.Length;
        if (n is 0 or > 64 || n != b.Length || heat.Length < n || divisor < 1)
            throw new ArgumentOutOfRangeException(nameof(divisor));
        Span<float> result = stackalloc float[2 * n + 4];
        var native = false;
        if (Native && !a.Overlaps(b) && !heat.Overlaps(a) && !heat.Overlaps(b))
        {
            int flags = (fixedA ? 1 : 0) | (fixedB ? 2 : 0) | (thermal ? 4 : 0);
            var fn = (delegate* unmanaged[Cdecl, SuppressGCTransition]<float*,float*,float*,nuint,int,float,int,float*,int>)
                DeckLayout.RustSections.ShareFn;
            fixed (float* first = a)
            fixed (float* second = b)
            fixed (float* cp = heat)
            fixed (float* dst = result)
                native = fn(first, second, cp, (nuint)n, divisor, minimum, flags, dst) == 0;
            if (native)
            {
                Interlocked.Increment(ref _shareCalls);
                if (!DeckLayout.RustSections.Verify)
                {
                    if (!fixedA) result[..n].CopyTo(a);
                    if (!fixedB) result.Slice(n, n).CopyTo(b);
                    return new Flux(result[^4], result[^3], result[^2], result[^1]);
                }
            }
        }

        float net = 0, absolute = 0, toSecond = 0, toFirst = 0;
        for (var i = 0; i < n; i++)
        {
            var delta = (a[i] - b[i]) / divisor;
            if (!(MathF.Abs(delta) >= minimum))
                continue;
            if (thermal)
            {
                if (delta > 0) toSecond += delta * heat[i];
                else toFirst -= delta * heat[i];
            }
            if (!fixedA) a[i] -= delta;
            if (!fixedB) b[i] += delta;
            net += delta;
            absolute += MathF.Abs(delta);
        }
        var managed = new Flux(net, absolute, toSecond, toFirst);
        if (native && (!a.SequenceEqual(result[..n]) || !b.SequenceEqual(result.Slice(n, n)) ||
            managed != new Flux(result[^4], result[^3], result[^2], result[^1])))
            RejectNativeResult();
        return managed;
    }
}
