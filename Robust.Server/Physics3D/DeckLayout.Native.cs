using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Robust.Server.Physics3D;

public sealed partial class DeckLayout
{
    // One opt-in module per server process. Only load a library shipped next to the executable.
    internal static class RustSections
    {
        private static readonly string? Mode = Environment.GetEnvironmentVariable("P_DECK_RUST");
        internal static readonly bool Verify = Mode == "verify";
        private static readonly nint MergeFn;
        private static readonly nint PiecesFn;
        internal static readonly nint RankFn;
        internal static readonly nint AirFn;
        internal static readonly nint ShareFn;
        internal static readonly nint BatchFn;
        internal static readonly nint PathFn;
        internal static readonly nint HullFn;
        private static int _faulted;
        private static long _calls;
        private static long _pieces;

        internal static bool Active => MergeFn != 0 && Volatile.Read(ref _faulted) == 0;
        internal static long Calls => Interlocked.Read(ref _calls);
        internal static long PiecesCalls => Interlocked.Read(ref _pieces);

        static RustSections()
        {
            if (Mode is not ("on" or "verify"))
                return;
            var name = OperatingSystem.IsWindows() ? "p_deck_sections.dll" : "libp_deck_sections.so";
            if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
                RuntimeInformation.ProcessArchitecture == Architecture.X64 &&
                NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, name), out var lib))
            {
                if (NativeLibrary.TryGetExport(lib, "p_deck_merge16_v1", out var merge) &&
                    NativeLibrary.TryGetExport(lib, "p_deck_pieces_v1", out var pieces) &&
                    NativeLibrary.TryGetExport(lib, "p_rank_v1", out var rank) &&
                    NativeLibrary.TryGetExport(lib, "p_air_samples_v1", out var air) &&
                    NativeLibrary.TryGetExport(lib, "p_path_v2", out var path) &&
                    NativeLibrary.TryGetExport(lib, "p_share_batch_v1", out var batch) &&
                    NativeLibrary.TryGetExport(lib, "p_share_v1", out var share))
                {
                    MergeFn = merge;
                    PiecesFn = pieces;
                    RankFn = rank;
                    AirFn = air;
                    PathFn = path;
                    ShareFn = share;
                    BatchFn = batch;
                    // Older modules still provide the other kernels.
                    NativeLibrary.TryGetExport(lib, "p_hull_pairs_v1", out HullFn);
                    return;
                }
                NativeLibrary.Free(lib);
            }
            System.Console.Error.WriteLine("[RustDeck] Native module unavailable, using C#.");
        }

        internal static void Stop()
        {
            if (Interlocked.Exchange(ref _faulted, 1) == 0)
                System.Console.Error.WriteLine("[RustDeck] Invalid result. Disabled until restart. Continuing with C#.");
        }

        internal static unsafe int Run(DeckTile[] tiles, Span<ushort> output)
        {
            if (tiles.Length != 256 || output.Length != 256 || !Active)
                return -1;
            var func = (delegate* unmanaged[Cdecl]<byte*, nuint, ushort*, nuint, int>)MergeFn;
            int n;
            fixed (DeckTile* input = tiles)
            fixed (ushort* result = output)
                n = func((byte*)input, (nuint)tiles.Length, result, (nuint)output.Length);
            if (Interlocked.Increment(ref _calls) == 1)
                System.Console.Error.WriteLine($"[RustDeck] First section, mode={Mode}.");
            return n;
        }

        internal static unsafe int Pieces(Span<DeckTile> tiles, ReadOnlySpan<int> links, Span<int> queue)
        {
            var sections = tiles.Length / 256;
            if (sections * 256 != tiles.Length || links.Length != sections * 6 || !Active)
                return -1;
            var func = (delegate* unmanaged[Cdecl]<byte*, nuint, int*, int*, nuint, int>)PiecesFn;
            Interlocked.Increment(ref _pieces);
            fixed (DeckTile* input = tiles)
            fixed (int* edges = links)
            fixed (int* result = queue)
                return func((byte*)input, (nuint)sections, edges, result, (nuint)queue.Length);
        }
    }

    public List<List<DeckCell>> ConnectedPieces()
    {
        // Avoid allocating dense scratch for a small or extremely sparse hull.
        if (!RustSections.Active || Count < 256 || _sections.Count > 4096 || Count < _sections.Count * 32)
            return ManagedPieces();

        var native = NativePieces();
        if (native != null && !RustSections.Verify)
            return native;

        var managed = ManagedPieces();
        if (native == null || !SamePieces(native, managed))
            RustSections.Stop();
        return managed;
    }

    private static bool SamePieces(List<List<DeckCell>> a, List<List<DeckCell>> b)
    {
        if (a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Count != b[i].Count)
                return false;
            for (var j = 0; j < a[i].Count; j++)
            {
                var x = a[i][j];
                var y = b[i][j];
                if (x.X != y.X || x.Y != y.Y || x.Deck != y.Deck || x.Tile != y.Tile)
                    return false;
            }
        }
        return true;
    }

    private List<List<DeckCell>>? NativePieces()
    {
        var count = _sections.Count;
        var tiles = ArrayPool<DeckTile>.Shared.Rent(count * 256);
        var links = ArrayPool<int>.Shared.Rent(count * 6);
        var order = ArrayPool<int>.Shared.Rent(Count);
        try
        {
            var keys = new (int Deck, int Y, int X)[count];
            var ids = new Dictionary<(int Deck, int Y, int X), int>(count);
            var blocks = new Section[count];
            var i = 0;
            foreach (var (key, block) in _sections)
            {
                keys[i] = key;
                ids.Add(key, i);
                blocks[i] = block;
                block.Tiles.CopyTo(tiles, i * 256);
                i++;
            }
            for (i = 0; i < count; i++)
            {
                var (z, y, x) = keys[i];
                links[6 * i] = ids.GetValueOrDefault((z, y, x - 1), -1);
                links[6 * i + 1] = ids.GetValueOrDefault((z, y, x + 1), -1);
                links[6 * i + 2] = ids.GetValueOrDefault((z, y - 1, x), -1);
                links[6 * i + 3] = ids.GetValueOrDefault((z, y + 1, x), -1);
                links[6 * i + 4] = ids.GetValueOrDefault((z + 1, y, x), -1);
                links[6 * i + 5] = ids.GetValueOrDefault((z - 1, y, x), -1);
            }

            var scratch = tiles.AsSpan(0, count * 256);
            if (RustSections.Pieces(scratch, links.AsSpan(0, count * 6), order.AsSpan(0, Count)) != Count)
                return null;

            // Reuse scratch to reject duplicates. Reconstruct from the original immutable sections.
            scratch.Clear();
            var parts = new List<List<DeckCell>>();
            for (i = 0; i < Count;)
            {
                if (order[i] >= 0)
                    return null;
                var end = i + 1;
                while (end < Count && order[end] >= 0)
                    end++;
                order[i] = ~order[i];
                var part = new List<DeckCell>(end - i);
                for (; i < end; i++)
                {
                    var slot = order[i];
                    if ((uint)slot >= (uint)scratch.Length || scratch[slot] != DeckTile.Empty)
                        return null;
                    var material = blocks[slot >> 8].Tiles[slot & 255];
                    if (material == DeckTile.Empty)
                        return null;
                    scratch[slot] = material;
                    var (z, y, x) = keys[slot >> 8];
                    part.Add(new DeckCell(x * Side + (slot & 15), y * Side + ((slot >> 4) & 15), z, material));
                }
                parts.Add(part);
                if (part.Count > parts[0].Count)
                    (parts[0], parts[^1]) = (part, parts[0]);
            }
            return parts;
        }
        finally
        {
            ArrayPool<DeckTile>.Shared.Return(tiles);
            ArrayPool<int>.Shared.Return(links);
            ArrayPool<int>.Shared.Return(order);
        }
    }

    private static void Merge(Section section, int x0, int y0, int deck)
    {
        if (!RustSections.Active)
        {
            MergeManaged(section, x0, y0, deck);
            return;
        }

        bool verify = RustSections.Verify;
        if (verify)
            MergeManaged(section, x0, y0, deck);
        if (!TryRustMerge(section, x0, y0, deck, verify))
        {
            RustSections.Stop();
            if (!verify)
                MergeManaged(section, x0, y0, deck);
        }
    }

    private static bool TryRustMerge(Section section, int x0, int y0, int deck, bool verify)
    {
        Span<ushort> output = stackalloc ushort[256];
        int n = RustSections.Run(section.Tiles, output);
        if ((uint)n > (uint)output.Length || (verify && section.Boxes.Count != n))
            return false;
        if (!verify)
            section.Boxes.Clear();

        int covered = 0;
        for (int i = 0; i < n; i++)
        {
            var packed = output[i];
            int x = packed & 15, y = (packed >> 4) & 15;
            int w = ((packed >> 8) & 15) + 1, h = (packed >> 12) + 1;
            var tile = section.Tiles[packed & 255];
            if (x + w > Side || y + h > Side || tile is not (DeckTile.Floor or DeckTile.Wall))
                return false;
            covered += w * h;
            var depth = tile == DeckTile.Wall ? Height : Thickness;
            var center = new Vector3(x0 + x + w * 0.5f, y0 + y + h * 0.5f,
                deck * Height - Thickness + depth * 0.5f);
            var box = new HullBox(center, new Vector3(w, h, depth),
                w * h * (tile == DeckTile.Wall ? 150 : 50));
            if (!verify)
                section.Boxes.Add(box);
            else if (section.Boxes[i] != box)
                return false;
        }
        if (covered != section.Count)
            return false;
        section.Dirty = false;
        return true;
    }
}
