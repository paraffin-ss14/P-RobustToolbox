using System;
using System.Text;

namespace Robust.Server;

public static class SlowTicks
{
    private static readonly string?[] Buffer = new string?[128];
    private static int _next, _count;
    private static long _total;
    internal static void Record(string line)
    {
        Buffer[_next] = line;
        _next = (_next + 1) % Buffer.Length;
        _count = Math.Min(_count + 1, Buffer.Length);
        _total++;
    }

    // Only read on the simulation thread. Log throttling does not affect the ring.
    public static string Report(int limit)
    {
        var count = Math.Clamp(limit, 0, _count);
        var result = new StringBuilder($"Slow ticks total={_total} retained={_count} shown={count}");
        for (var i = count; i > 0; i--)
            result.AppendLine().Append(Buffer[(_next + Buffer.Length - i) % Buffer.Length]);
        return result.AppendLine().Append("End slow ticks").ToString();
    }
}
