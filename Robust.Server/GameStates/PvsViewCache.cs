using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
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

    // Moving eyes can keep the same chunk set for many ticks. Geometry is reused
    // only when all entries still share one transform and map.
    private ServerBatch.Point[] _points = [];
    private bool _homogeneous;

    public bool TryRestore(PvsSession session, long revision)
    {
        if (revision != _revision || _inputs.Count != session.ChunkSet.Count)
            return false;

        var eye = session.Viewers[0];
        var moved = !_eye.Equals(eye);
        if (moved && (!_homogeneous || _inputs.Count == 0 || eye.Position.MapId != _inputs[0].Position.MapId ||
            !float.IsFinite(eye.Scale) || eye.Scale <= 0))
            return false;

        var index = 0;
        foreach (var chunk in session.ChunkSet)
        {
            var input = _inputs[index++];
            if (chunk != input.Chunk || !chunk.Position.Equals(input.Position) ||
                chunk.InvWorldMatrix != input.Inverse)
                return false;
        }

        if (moved)
        {
            var pos = eye.Position.Position;
            var local = Vector2.Transform(pos, _inputs[0].Inverse);
            var count = _inputs.Count;
            Span<ServerBatch.Distance> ranks = stackalloc ServerBatch.Distance[count];
            ServerBatch.Rank(_points.AsSpan(0, count), new(pos, local), eye.Scale, ranks);
            var d = session.ChunkDistanceSq;
            CollectionsMarshal.SetCount(d, count);
            for (var i = 0; i < count; i++)
            {
                d[i] = ranks[i].Squared;
                _sorted[i] = (_inputs[i].Chunk, ranks[i].Chebyshev);
            }
            CollectionsMarshal.AsSpan(d).Sort(CollectionsMarshal.AsSpan(_sorted));
            _eye = eye;
        }
        session.Chunks.AddRange(_sorted);
        return true;
    }

    public void Save(PvsSession session, long revision)
    {
        _inputs.Clear();
        _sorted.Clear();
        _eye = session.Viewers[0];
        _homogeneous = session.ChunkSet.Count is >= 16 and <= 256;
        foreach (var chunk in session.ChunkSet)
        {
            if (_inputs.Count != 0 && (_inputs[0].Inverse != chunk.InvWorldMatrix ||
                _inputs[0].Position.MapId != chunk.Position.MapId))
                _homogeneous = false;
            _inputs.Add((chunk, chunk.Position, chunk.InvWorldMatrix));
        }

        if (_homogeneous)
        {
            if (_points.Length < _inputs.Count)
                _points = new ServerBatch.Point[_inputs.Count];
            for (var i = 0; i < _inputs.Count; i++)
                _points[i] = new(_inputs[i].Position.Position, _inputs[i].Chunk.Centre);
        }
        _sorted.AddRange(session.Chunks);
        _revision = revision;
    }
}
