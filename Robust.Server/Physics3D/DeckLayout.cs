using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.Serialization.Manager.Attributes;

namespace Robust.Server.Physics3D;

public enum DeckTile : byte
{
    Empty,
    Floor,
    Wall,
}

[DataDefinition]
public partial struct DeckCell
{
    [DataField] public int X;
    [DataField] public int Y;
    [DataField] public int Deck;
    [DataField] public DeckTile Tile;

    public DeckCell(int x, int y, int deck, DeckTile tile = DeckTile.Floor)
    {
        X = x;
        Y = y;
        Deck = deck;
        Tile = tile;
    }
}

public readonly record struct HullBox(Vector3 Center, Vector3 Size, float Mass);

/// <summary>
/// Coordinates are local to the hull, in metres. The top of a floor is at deck * Height.
/// The integer lattice is sparse. Edits invalidate only the affected 16 x 16 sections.
/// </summary>
public sealed partial class DeckLayout
{
    public const float Height = 3;
    public const float Thickness = 0.15f;
    private const int Side = 16;
    private readonly SortedDictionary<(int Deck, int Y, int X), Section> _sections = new();
    public int Count { get; private set; }
    internal long Mass { get; private set; }

    private sealed class Section
    {
        public readonly DeckTile[] Tiles = new DeckTile[Side * Side];
        public readonly List<HullBox> Boxes = new();
        public bool Dirty = true;
        public int Count;
    }

    public DeckLayout(IEnumerable<DeckCell> cells)
    {
        foreach (var cell in cells)
            Set(cell);
    }

    // Arithmetic shifts and masking preserve the section/local decomposition for negatives.
    public bool Set(DeckCell cell)
    {
        if (cell.Tile > DeckTile.Wall || cell.X is < -100000 or > 100000 ||
            cell.Y is < -100000 or > 100000 || cell.Deck is < -4096 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(cell));

        var key = (cell.Deck, cell.Y >> 4, cell.X >> 4);
        if (!_sections.TryGetValue(key, out var section))
        {
            if (cell.Tile == DeckTile.Empty)
                return false;
            _sections.Add(key, section = new Section());
        }

        ref var tile = ref section.Tiles[(cell.Y & 15) * Side + (cell.X & 15)];
        if (tile == cell.Tile)
            return false;
        var delta = (cell.Tile == DeckTile.Empty ? 0 : 1) - (tile == DeckTile.Empty ? 0 : 1);
        Count += delta;
        section.Count += delta;
        Mass += delta * 50 + ((cell.Tile == DeckTile.Wall ? 1 : 0) - (tile == DeckTile.Wall ? 1 : 0)) * 100;
        tile = cell.Tile;
        section.Dirty = true;
        if (section.Count == 0)
            _sections.Remove(key);
        return true;
    }

    public IEnumerable<DeckCell> Cells()
    {
        foreach (var ((deck, y, x), section) in _sections)
        {
            for (var i = 0; i < section.Tiles.Length; i++)
            {
                if (section.Tiles[i] != DeckTile.Empty)
                    yield return new DeckCell(x * Side + i % Side, y * Side + i / Side, deck, section.Tiles[i]);
            }
        }
    }

    // Each region owns its sections. This stage never touches BEPU or the ECS.
    internal void PrepareBoxes()
    {
        foreach (var ((deck, y, x), section) in _sections)
            if (section.Dirty)
                Merge(section, x * Side, y * Side, deck);
    }

    public IEnumerable<HullBox> GetBoxes()
    {
        foreach (var ((deck, y, x), section) in _sections)
        {
            if (section.Dirty)
                Merge(section, x * Side, y * Side, deck);
            foreach (var box in section.Boxes)
                yield return box;
        }
    }

    /// <summary>
    /// A floor joins its four horizontal neighbours. A wall also reaches the underside
    /// of the deck above. Return the largest piece first with deterministic tie breaking.
    /// </summary>
    private List<List<DeckCell>> ManagedPieces()
    {
        var remaining = new Dictionary<(int X, int Y, int Deck), DeckTile>(Count);
        foreach (var cell in Cells())
            remaining.Add((cell.X, cell.Y, cell.Deck), cell.Tile);
        var result = new List<List<DeckCell>>();
        foreach (var seed in Cells())
        {
            if (!remaining.Remove((seed.X, seed.Y, seed.Deck)))
                continue;
            var part = new List<DeckCell> { seed };
            for (var i = 0; i < part.Count; i++)
            {
                var cell = part[i];
                Visit(cell.X - 1, cell.Y, cell.Deck);
                Visit(cell.X + 1, cell.Y, cell.Deck);
                Visit(cell.X, cell.Y - 1, cell.Deck);
                Visit(cell.X, cell.Y + 1, cell.Deck);
                if (cell.Tile == DeckTile.Wall)
                    Visit(cell.X, cell.Y, cell.Deck + 1);
                if (remaining.GetValueOrDefault((cell.X, cell.Y, cell.Deck - 1)) == DeckTile.Wall)
                    Visit(cell.X, cell.Y, cell.Deck - 1);
            }
            result.Add(part);
            if (part.Count > result[0].Count)
                (result[0], result[^1]) = (part, result[0]);

            void Visit(int x, int y, int z)
            {
                if (remaining.Remove((x, y, z), out var tile))
                    part.Add(new DeckCell(x, y, z, tile));
            }
        }
        return result;
    }

    private static void MergeManaged(Section section, int x0, int y0, int deck)
    {
        Span<DeckTile> pending = stackalloc DeckTile[Side * Side];
        section.Tiles.CopyTo(pending);
        section.Boxes.Clear();
        for (var i = 0; i < pending.Length; i++)
        {
            var tile = pending[i];
            if (tile == DeckTile.Empty)
                continue;
            var x = i % Side;
            var y = i / Side;
            var w = 1;
            var h = 1;
            while (x + w < Side && pending[i + w] == tile)
                w++;
            while (y + h < Side)
            {
                var j = 0;
                for (; j < w && pending[i + h * Side + j] == tile; j++) { }
                if (j != w)
                    break;
                h++;
            }
            for (var row = 0; row < h; row++)
                pending.Slice(i + row * Side, w).Clear();

            // A wall includes the floor below it and reaches the underside of the next deck.
            var depth = tile == DeckTile.Wall ? Height : Thickness;
            var center = new Vector3(x0 + x + w * 0.5f, y0 + y + h * 0.5f,
                deck * Height - Thickness + depth * 0.5f);
            section.Boxes.Add(new HullBox(center, new Vector3(w, h, depth),
                w * h * (tile == DeckTile.Wall ? 150 : 50)));
        }
        section.Dirty = false;
    }
}
