using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using BepuPhysics;
using BepuPhysics.Collidables;
using Robust.Shared.GameObjects;

namespace Robust.Server.Physics3D;

public sealed partial class PhysicsWorld3D
{
    private DeckTerrain? _terrain;

    /// <summary>
    /// Attach the fixed interior of a vessel to its own local simulation. The owner
    /// identifies all deck surfaces in ray casts, without inventing entity IDs.
    /// Dynamic hulls, docking constraints and map-space motion use Add as before.
    /// </summary>
    public DeckTerrain CreateDeckTerrain(EntityUid owner)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!owner.IsValid() || _bodies.ContainsKey(owner) || _terrain != null)
            throw new InvalidOperationException("Expected one unique terrain owner per interior.");
        return _terrain = new DeckTerrain(this, owner);
    }

    /// <summary>One BEPU static per occupied 32 x 32 region on each level.</summary>
    public sealed class DeckTerrain
    {
        private readonly PhysicsWorld3D _world;
        private readonly Dictionary<(int Deck, int Y, int X), Region> _regions = new();
        private readonly SortedSet<(int Deck, int Y, int X)> _dirty = new();
        private sealed class Region
        {
            public readonly DeckLayout Layout = new(Array.Empty<DeckCell>());
            public StaticHandle? Handle;
            public TypedIndex Shape;
            public int Boxes;
        }

        internal DeckTerrain(PhysicsWorld3D world, EntityUid owner)
        {
            _world = world;
            Owner = owner;
        }

        public EntityUid Owner { get; }
        public int Count { get; private set; }
        public long Mass { get; private set; }
        public int RegionCount => _regions.Count;
        public int ShapeCount { get; private set; }
        private static long _parallelRegions;
        private readonly List<Region> _preparation = new();
        private Action<int>? _prepare;
        private void PrepareRegion(int index) => _preparation[index].Layout.PrepareBoxes();
        public static long ParallelRegions => Interlocked.Read(ref _parallelRegions);
        private static readonly ParallelOptions Options = new()
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8)
        };

        // Read after Flush. The caller owns the list and may retain it until the next edit.
        public void CopyUpperBoxes(List<HullBox> target)
        {
            target.Clear();
            foreach (var (key, region) in _regions)
                if (key.Deck > 0)
                    target.AddRange(region.Layout.GetBoxes());
        }

        public bool Set(DeckCell cell)
        {
            ObjectDisposedException.ThrowIf(_world._disposed, this);
            // Arithmetic shifts keep cells -32 through -1 in the same region.
            var key = (cell.Deck, cell.Y >> 5, cell.X >> 5);
            var exists = _regions.TryGetValue(key, out var region);
            region ??= new Region();
            var before = region.Layout.Count;
            var mass = region.Layout.Mass;
            if (!region.Layout.Set(cell))
                return false;
            if (!exists)
                _regions.Add(key, region);
            Count += region.Layout.Count - before;
            Mass += region.Layout.Mass - mass;
            _dirty.Add(key);
            return true;
        }

        /// <summary>Apply all edits between simulation steps. Return the number of affected regions.</summary>
        public int Flush()
        {
            ObjectDisposedException.ThrowIf(_world._disposed, this);
            var changed = _dirty.Count;
            if (changed >= 8 && Options.MaxDegreeOfParallelism > 1)
            {
                _preparation.EnsureCapacity(changed);
                var cells = 0;
                foreach (var key in _dirty)
                {
                    var r = _regions[key];
                    _preparation.Add(r);
                    cells += r.Layout.Count;
                }
                try
                {
                    if (cells >= 1024)
                    {
                        Parallel.For(0, changed, Options, _prepare ??= PrepareRegion);
                        Interlocked.Add(ref _parallelRegions, changed);
                    }
                }
                finally
                {
                    _preparation.Clear();
                }
            }

            // Commit in sorted order. Shapes, handles, and wake-ups stay on the owner thread.
            foreach (var key in _dirty)
            {
                var region = _regions[key];
                if (region.Layout.Count == 0)
                {
                    Release(region);
                    _regions.Remove(key);
                    continue;
                }

                var spec = new BodySpec3D(Shape3D.Hull, default, Fixed: true, GravityScale: 0);
                var shape = _world.MakeShape(spec, region.Layout, out _, out var center, out var boxes);
                StaticHandle handle;
                try
                {
                    // Add and Remove wake sleeping bodies overlapping the new and old bounds.
                    handle = _world._sim.Statics.Add(new StaticDescription(center, Quaternion.Identity, shape));
                }
                catch
                {
                    _world._sim.Shapes.RecursivelyRemoveAndDispose(shape, _world._pool);
                    throw;
                }
                Release(region);
                region.Handle = handle;
                region.Shape = shape;
                region.Boxes = boxes;
                ShapeCount += boxes;
            }
            _dirty.Clear();
            return changed;
        }

        private void Release(Region region)
        {
            if (region.Handle is not { } handle)
                return;
            _world._sim.Statics.Remove(handle);
            _world._sim.Shapes.RecursivelyRemoveAndDispose(region.Shape, _world._pool);
            ShapeCount -= region.Boxes;
            region.Handle = null;
        }

        internal void Clear()
        {
            foreach (var region in _regions.Values)
                Release(region);
            _regions.Clear();
            _dirty.Clear();
            Count = 0;
            Mass = 0;
        }
    }
}
