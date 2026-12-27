using System;
using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;

namespace Robust.Server.GameStates;

// Only geometric work is cached. Visibility masks, contents, overrides and
// per-session budgets are still evaluated on every pass.
internal sealed class PvsViewCache
{
    public readonly Window Map = new();
    public Window? Grid;

    internal sealed class Window
    {
        private EntityUid _root;
        private long _revision = -1;
        private Vector2i _min;
        private Vector2i _size;
        private PvsChunk?[] _previous = [];
        private PvsChunk?[] _scratch = [];
        public readonly List<PvsChunk> Present = new();

        public bool Refresh(EntityUid root, Vector2 position, float range, long revision,
            Dictionary<PvsChunkLocation, PvsChunk> chunks)
        {
            var delta = new Vector2(range);
            var min = PvsSystem.GetChunkIndices(position - delta);
            var max = PvsSystem.GetChunkIndices(position + delta);
            var size = max - min + Vector2i.One;
            if (size.X is < 1 or > 16 || size.Y is < 1 or > 16)
                return false;

            var reuse = _root == root && _revision == revision;
            if (reuse && _min == min && _size == size)
                return true;

            Present.Clear();
            if (_scratch.Length < size.X * size.Y)
                _scratch = new PvsChunk?[size.X * size.Y];

            // Same order as ChunkIndicesEnumerator, including when a camera
            // shifts by one cell. Look up only the newly exposed strips.
            for (var x = 0; x < size.X; x++)
            for (var y = 0; y < size.Y; y++)
            {
                var cell = min + new Vector2i(x, y);
                var old = cell - _min;
                PvsChunk? chunk;
                if (reuse && (uint)old.X < (uint)_size.X && (uint)old.Y < (uint)_size.Y)
                    chunk = _previous[old.X * _size.Y + old.Y];
                else
                    chunks.TryGetValue(new PvsChunkLocation(root, cell), out chunk);

                _scratch[x * size.Y + y] = chunk;
                if (chunk != null)
                    Present.Add(chunk);
            }

            Array.Clear(_previous);
            (_previous, _scratch) = (_scratch, _previous);
            _revision = revision;
            _root = root;
            _min = min;
            _size = size;
            return true;
        }
    }

    private long _revision = -1;
    private (EntityUid Uid, MapCoordinates Position, float Scale) _eye;
    private readonly List<(PvsChunk Chunk, MapCoordinates Position, Matrix3x2 Inverse)> _inputs = new();
    private readonly List<(PvsChunk Chunk, float Distance)> _sorted = new();

    public bool TryRestore(PvsSession session, long revision)
    {
        if (revision != _revision || _inputs.Count != session.ChunkSet.Count ||
            !_eye.Equals(session.Viewers[0]))
            return false;

        var index = 0;
        foreach (var chunk in session.ChunkSet)
        {
            var input = _inputs[index++];
            if (chunk != input.Chunk || !chunk.Position.Equals(input.Position) ||
                chunk.InvWorldMatrix != input.Inverse)
                return false;
        }

        session.Chunks.AddRange(_sorted);
        return true;
    }

    public void Save(PvsSession session, long revision)
    {
        _inputs.Clear();
        _sorted.Clear();
        _eye = session.Viewers[0];
        foreach (var chunk in session.ChunkSet)
            _inputs.Add((chunk, chunk.Position, chunk.InvWorldMatrix));
        _sorted.AddRange(session.Chunks);
        _revision = revision;
    }
}
