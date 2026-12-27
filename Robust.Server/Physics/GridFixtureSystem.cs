using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using Robust.Server.Console;
using Robust.Server.Physics.Components;
using Robust.Shared;
using Robust.Shared.Collections;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.Physics
{
    /// <summary>
    /// Handles generating fixtures for MapGrids.
    /// </summary>
    public sealed partial class GridFixtureSystem : SharedGridFixtureSystem
    {
        [Dependency] private IConfigurationManager _cfg = default!;
        [Dependency] private IConGroupController _conGroup = default!;
        [Dependency] private EntityLookupSystem _lookup = default!;
        [Dependency] private SharedMapSystem _maps = default!;
        [Dependency] private SharedPhysicsSystem _physics = default!;
        [Dependency] private SharedTransformSystem _xformSystem = default!;
        [Dependency] private EntityQuery<MapGridComponent> _gridQuery = default!;
        [Dependency] private EntityQuery<MapComponent> _mapQuery = default!;
        [Dependency] private EntityQuery<PhysicsComponent> _bodyQuery = default!;
        [Dependency] private EntityQuery<GridSplitNodeComponent> _splitNodeQuery = default!;
        [Dependency] private EntityQuery<TransformComponent> _xformQuery = default!;

        /// <summary>
        /// Sessions to receive nodes for debug purposes.
        /// </summary>
        private readonly HashSet<ICommonSession> _subscribedSessions = new();

        private readonly HashSet<ChunkSplitNode> _firstIsland = new();
        private readonly Queue<ChunkSplitNode> _splitFrontier = new(4);
        private readonly List<HashSet<ChunkSplitNode>> _splitGrids = new(1);
        private readonly Dictionary<HashSet<ChunkSplitNode>, int> _splitGridSizes = new();
        private readonly HashSet<Vector2i> _splitTilePositions = new();
        private Comparison<HashSet<ChunkSplitNode>> _splitGridSizeComparison = default!;

        /// <summary>
        /// Recursion detection to avoid splitting while handling an existing split
        /// </summary>
        private bool _isSplitting;

        internal bool SplitAllowed = true;

        private HashSet<EntityUid> _entSet = new();

        public override void Initialize()
        {
            base.Initialize();

            _splitGridSizeComparison = (x, y) => _splitGridSizes[x].CompareTo(_splitGridSizes[y]);

            SubscribeNetworkEvent<RequestGridNodesMessage>(OnDebugRequest);
            SubscribeNetworkEvent<StopGridNodesMessage>(OnDebugStopRequest);

            Subs.CVar(_cfg, CVars.GridSplitting, SetSplitAllowed, true);
        }

        private void SetSplitAllowed(bool value)
        {
            if (SplitAllowed == value)
                return;

            SplitAllowed = value;

            if (!value)
            {
                var toRemove = new ValueList<EntityUid>();
                var splitQuery = EntityQueryEnumerator<GridSplitNodeComponent>();
                while (splitQuery.MoveNext(out var uid, out _))
                {
                    toRemove.Add(uid);
                }

                foreach (var uid in toRemove)
                {
                    RemComp<GridSplitNodeComponent>(uid);
                }

                return;
            }

            var grids = new List<Entity<MapGridComponent>>();
            var gridQuery = EntityQueryEnumerator<MapGridComponent>();
            while (gridQuery.MoveNext(out var uid, out var grid))
            {
                if (!CanHaveSplitNodes(uid))
                    continue;

                grids.Add((uid, grid));
            }

            foreach (var (uid, grid) in grids)
            {
                GenerateSplitNodes(uid, grid);
                CheckSplits(uid);
            }
        }

        public override void Shutdown()
        {
            base.Shutdown();
            _subscribedSessions.Clear();
        }

        /// <summary>
        /// Due to how MapLoader works need to ensure grid exists in dictionary before it's initialised.
        /// </summary>
        internal void EnsureGrid(EntityUid uid)
        {
            if (!CanHaveSplitNodes(uid))
                return;

            EnsureComp<GridSplitNodeComponent>(uid);
        }

        protected override void OnGridInit(GridInitializeEvent ev)
        {
            EnsureGrid(ev.EntityUid);
            base.OnGridInit(ev);
        }

        [SubscribeLocalEvent]
        private void OnGridRemoval(GridRemovalEvent ev)
        {
            RemCompDeferred<GridSplitNodeComponent>(ev.EntityUid);
        }

        #region Debug

        private void OnDebugRequest(RequestGridNodesMessage msg, EntitySessionEventArgs args)
        {
            if (!_conGroup.CanCommand(args.SenderSession, ShowGridNodesCommand)) return;

            AddDebugSubscriber(args.SenderSession);
        }

        private void OnDebugStopRequest(StopGridNodesMessage msg, EntitySessionEventArgs args)
        {
            RemoveDebugSubscriber(args.SenderSession);
        }

        public bool IsSubscribed(ICommonSession session)
        {
            return _subscribedSessions.Contains(session);
        }

        public void AddDebugSubscriber(ICommonSession session)
        {
            if (!_subscribedSessions.Add(session)) return;

            var query = EntityQueryEnumerator<GridSplitNodeComponent>();
            while (query.MoveNext(out var uid, out _))
            {
                SendNodeDebug(uid);
            }
        }

        public void RemoveDebugSubscriber(ICommonSession session)
        {
            _subscribedSessions.Remove(session);
        }

        private void SendNodeDebug(EntityUid uid)
        {
            if (_subscribedSessions.Count == 0) return;

            var msg = new ChunkSplitDebugMessage
            {
                Grid = GetNetEntity(uid),
            };

            if (!_splitNodeQuery.TryGetComponent(uid, out var splitComp))
                return;

            foreach (var (index, group) in splitComp.Nodes)
            {
                var list = new List<List<Vector2i>>();
                // To avoid double-sending connections.
                var conns = new HashSet<ChunkSplitNode>();

                foreach (var node in group.Nodes)
                {
                    conns.Add(node);
                    list.Add(node.GetTileIndices().ToList());

                    foreach (var neighbor in node.Neighbors)
                    {
                        if (conns.Contains(neighbor)) continue;

                        msg.Connections.Add((
                            node.GetCentre() + node.Group.Chunk.Indices * node.Group.Chunk.ChunkSize,
                            neighbor.GetCentre() + neighbor.Group.Chunk.Indices * neighbor.Group.Chunk.ChunkSize));
                    }
                }

                msg.Nodes.Add(index, list);
            }

            foreach (var session in _subscribedSessions)
            {
                RaiseNetworkEvent(msg, session.Channel);
            }
        }

        #endregion

        /// <summary>
        /// Check for any potential splits.
        /// </summary>
        public void CheckSplits(EntityUid uid)
        {
            if (!_splitNodeQuery.TryGetComponent(uid, out var splitComp))
                return;

            var dirtyNodes = new HashSet<ChunkSplitNode>(splitComp.Nodes.Count);

            foreach (var group in splitComp.Nodes.Values)
            {
                foreach (var node in group.Nodes)
                {
                    dirtyNodes.Add(node);
                }
            }

            CheckSplits(uid, dirtyNodes);
        }

        /// <summary>
        /// Check for splits on the specified nodes.
        /// </summary>
        private void CheckSplits(EntityUid uid, HashSet<ChunkSplitNode> dirtyNodes, MapGridComponent? grid = null)
        {
            if (_isSplitting || !SplitAllowed ||
               !CanHaveSplitNodes(uid) ||
               !_gridQuery.Resolve(uid, ref grid, false) ||
               !_splitNodeQuery.TryGetComponent(uid, out var splitComp) ||
               !grid.CanSplit)
            {
                return;
            }

            if (dirtyNodes.Count < 2)
            {
                SendNodeDebug(uid);
                return;
            }

            _isSplitting = true;
            try
            {
                FindAndSplitGrids(uid, dirtyNodes, grid, splitComp);
            }
            finally
            {
                _splitGrids.Clear();
                _splitGridSizes.Clear();
                _splitFrontier.Clear();
                _firstIsland.Clear();
                _isSplitting = false;
            }

            SendNodeDebug(uid);
        }

        private void FindAndSplitGrids(EntityUid uid, HashSet<ChunkSplitNode> dirtyNodes,
            MapGridComponent grid, GridSplitNodeComponent splitComp)
        {
            while (dirtyNodes.Count > 0)
            {
                var originEnumerator = dirtyNodes.GetEnumerator();
                originEnumerator.MoveNext();
                var origin = originEnumerator.Current;
                originEnumerator.Dispose();
                _splitFrontier.Enqueue(origin);
                var foundSplits = _splitGrids.Count == 0 ? _firstIsland : new HashSet<ChunkSplitNode>();
                foundSplits.Add(origin);

                while (_splitFrontier.TryDequeue(out var split))
                {
                    // Once the first island contains every seed, no other island
                    // can be produced by this check. Don't walk the rest of the ship.
                    if (dirtyNodes.Remove(split) && dirtyNodes.Count == 0 && _splitGrids.Count == 0)
                        return;

                    foreach (var neighbor in split.Neighbors)
                    {
                        if (!foundSplits.Add(neighbor)) continue;

                        _splitFrontier.Enqueue(neighbor);
                    }
                }

                _splitGrids.Add(foundSplits);
            }

            var grids = _splitGrids;
            var oldGrid = grid;
            var oldGridUid = uid;

            // Split time
            if (grids.Count > 1)
            {
                Log.Debug($"Splitting {ToPrettyString(uid)} into {grids.Count} grids.");
                var sw = new Stopwatch();
                sw.Start();

                // We'll leave the biggest group as the original grid
                // anything smaller gets split off.
                _splitGridSizes.Clear();
                foreach (var sizeGroup in grids)
                {
                    var tileCount = 0;
                    foreach (var sizeNode in sizeGroup)
                        tileCount += sizeNode.TileCount;
                    _splitGridSizes[sizeGroup] = tileCount;
                }
                grids.Sort(_splitGridSizeComparison);

                var oldGridXform = _xformQuery.GetComponent(oldGridUid);
                var (gridPos, gridRot) = _xformSystem.GetWorldPositionRotation(oldGridXform);
                var mapBody = _bodyQuery.GetComponent(oldGridUid);
                var oldGridComp = grid;
                var newGrids = new EntityUid[grids.Count - 1];
                var mapId = oldGridXform.MapID;

                for (var i = 0; i < grids.Count - 1; i++)
                {
                    var group = grids[i];
                    var newGrid = _maps.CreateGridEntity(mapId);
                    var newGridUid = newGrid.Owner;
                    var newGridXform = _xformQuery.GetComponent(newGridUid);
                    EnsureComp<GridSplitNodeComponent>(newGridUid);
                    newGrids[i] = newGridUid;

                    var tileOffset = GetSplitTileOffset(group);
                    var worldOffset = gridRot.RotateVec(tileOffset * oldGrid.TileSize);

                    // Keep the same velocity and preserve world tile positions while moving the new grid origin close to its tiles.
                    _xformSystem.SetWorldPositionRotation(newGridUid, gridPos + worldOffset, gridRot, newGridXform);
                    var splitBody = _bodyQuery.GetComponent(newGridUid);
                    _physics.SetLinearVelocity(newGridUid, mapBody.LinearVelocity, body: splitBody);
                    _physics.SetAngularVelocity(newGridUid, mapBody.AngularVelocity, body: splitBody);

                    var gridComp = _gridQuery.GetComponent(newGridUid);
                    var tileData = new List<(Vector2i GridIndices, Tile Tile)>(_splitGridSizes[group]);
                    var oldTileData = new List<(Vector2i GridIndices, Tile Tile)>(tileData.Capacity);

                    // Gather all tiles up front and set once to minimise fixture change events
                    foreach (var node in group)
                    {
                        var offset = node.Group.Chunk.Indices * node.Group.Chunk.ChunkSize;

                        foreach (var index in node.GetTileIndices())
                        {
                            var tilePos = offset + index;
                            var tile = _maps.GetTileRef(oldGridUid, oldGrid, tilePos).Tile;
                            tileData.Add((tilePos - tileOffset, tile));
                            oldTileData.Add((tilePos, Tile.Empty));
                        }
                    }

                    _maps.SetTiles(newGrid.Owner, newGrid.Comp, tileData);
                    DebugTools.Assert(_gridQuery.HasComp(newGridUid), "A split grid had no tiles?");

                    // Set tiles on new grid + update anchored entities
                    foreach (var node in group)
                    {
                        var offset = node.Group.Chunk.Indices * node.Group.Chunk.ChunkSize;

                        foreach (var tile in node.GetTileIndices())
                        {
                            var tilePos = offset + tile;

                            // Access it directly because we're gonna be hammering it and want to keep allocs down.
                            var snapgrid = node.Group.Chunk.GetSnapGrid((ushort) tile.X, (ushort) tile.Y);
                            if (snapgrid == null || snapgrid.Count == 0) continue;

                            for (var j = snapgrid.Count - 1; j >= 0; j--)
                            {
                                var ent = snapgrid[j];
                                var xform = _xformQuery.GetComponent(ent);
                                _xformSystem.ReAnchor(ent, xform,
                                    oldGridComp, gridComp,
                                    tilePos, tilePos - tileOffset,
                                    oldGridUid, newGridUid,
                                    oldGridXform, newGridXform,
                                    Angle.Zero);
                                DebugTools.Assert(xform.Anchored);
                            }
                        }

                        // Update lookup ents
                        // Needs to be done before setting old tiles as they will be re-parented to the map.
                        // Build tile positions and union bounds so we can query once per node.
                        _splitTilePositions.Clear();
                        var nodeBounds = new Box2();
                        var first = true;

                        foreach (var tile in node.GetTileIndices())
                        {
                            var tilePos = offset + tile;
                            _splitTilePositions.Add(tilePos);
                            var tileBounds = _lookup.GetLocalBounds(tilePos, oldGrid.TileSize);
                            nodeBounds = first ? tileBounds : nodeBounds.Union(tileBounds);
                            first = false;
                        }

                        _entSet.Clear();
                        _lookup.GetLocalEntitiesIntersecting(oldGridUid, nodeBounds, _entSet, LookupFlags.All | ~LookupFlags.Uncontained | LookupFlags.Approximate);

                        foreach (var ent in _entSet)
                        {
                            var entXform = _xformQuery.GetComponent(ent);

                            if (entXform.ParentUid != oldGridUid)
                                continue;

                            var entTile = _maps.LocalToTile(oldGridUid, oldGrid, entXform.Coordinates);

                            if (!_splitTilePositions.Contains(entTile))
                                continue;

                            _xformSystem.SetCoordinates(ent, entXform, new EntityCoordinates(newGridUid, entXform.LocalPosition - tileOffset),
                                oldParent: oldGridXform, newParent: newGridXform);
                        }

                        splitComp.Nodes[node.Group.Chunk.Indices].Nodes.Remove(node);
                    }

                    var eevee = new PostGridSplitEvent(oldGridUid, newGridUid);
                    RaiseLocalEvent(uid, ref eevee, true);

                    // Set tiles on old grid
                    _maps.SetTiles(oldGridUid, oldGrid, oldTileData);
                    GenerateSplitNodes(newGridUid, newGrid);
                    SendNodeDebug(newGridUid);
                }

                // Cull all of the old chunk nodes.
                var toRemove = new RemQueue<ChunkNodeGroup>();

                foreach (var group in splitComp.Nodes.Values)
                {
                    if (group.Nodes.Count > 0) continue;
                    toRemove.Add(group);
                }

                foreach (var group in toRemove)
                {
                    splitComp.Nodes.Remove(group.Chunk.Indices);
                }

                // Allow content to react to the grid being split...
                var ev = new GridSplitEvent(newGrids, oldGridUid);
                RaiseLocalEvent(uid, ref ev, true);

                Log.Debug($"Split {grids.Count} grids in {sw.Elapsed}");
            }
        }

        private void GenerateSplitNodes(EntityUid gridUid, MapGridComponent grid)
        {
            if (!CanHaveSplitNodes(gridUid))
                return;

            var splitComp = EnsureComp<GridSplitNodeComponent>(gridUid);
            splitComp.Nodes.Clear();

            foreach (var chunk in _maps.GetMapChunks(gridUid, grid).Values)
            {
                var group = CreateNodes(gridUid, grid, chunk);
                splitComp.Nodes.Add(chunk.Indices, group);
            }
        }

        /// <summary>
        /// Creates all of the splitting nodes within this chunk; also consider neighbor chunks.
        /// </summary>
        private ChunkNodeGroup CreateNodes(EntityUid gridEuid, MapGridComponent grid, MapChunk chunk)
        {
            var group = new ChunkNodeGroup
            {
                Chunk = chunk,
            };

            // Each tile can enter the frontier only once. The normal 16x16
            // chunk needs 256 bytes of flags and at most 256 integer indices.
            var size = (int) chunk.ChunkSize;
            var count = checked(size * size);
            Span<bool> remaining = count <= 1024 ? stackalloc bool[count] : new bool[count];
            Span<int> frontier = count <= 1024 ? stackalloc int[count] : new int[count];
            for (var x = 0; x < size; x++)
            {
                for (var y = 0; y < size; y++)
                    remaining[x * size + y] = !chunk.GetTile((ushort)x, (ushort)y).IsEmpty;
            }

            // Preserve the original X-major order and neighbour traversal.
            for (var origin = 0; origin < count; origin++)
            {
                if (!remaining[origin])
                    continue;

                var node = new ChunkSplitNode { Group = group };
                var tail = 1;
                frontier[0] = origin;
                remaining[origin] = false;
                for (var head = 0; head < tail; head++)
                {
                    var offset = frontier[head];
                    var index = new Vector2i(offset / size, offset % size);
                    node.AddIndex(index);
                    var enumerator = new NeighborEnumerator(chunk, index);
                    while (enumerator.MoveNext(out var neighbor))
                    {
                        var next = neighbor.Value.X * size + neighbor.Value.Y;
                        if (!remaining[next])
                            continue;

                        remaining[next] = false;
                        frontier[tail++] = next;
                    }
                }

                node.CompactIndices();
                group.Nodes.Add(node);
            }

            // Build neighbors
            ChunkSplitNode? neighborNode;
            MapChunk? neighborChunk;

            // Check each tile for node neighbours on other chunks (not possible for us to have neighbours on the same chunk
            // as they would already be in our node).
            foreach (var chunkNode in group.Nodes)
            {
                foreach (var index in chunkNode.GetTileIndices())
                {
                    if (index.X != 0 && index.Y != 0 &&
                        index.X != chunk.ChunkSize - 1 && index.Y != chunk.ChunkSize - 1)
                        continue;

                    // Check for edge tiles.
                    if (index.X == 0)
                    {
                        // Check West
                        if (_maps.TryGetChunk(gridEuid, grid, new Vector2i(chunk.Indices.X - 1, chunk.Indices.Y), out neighborChunk) &&
                            TryGetNode(gridEuid, neighborChunk, new Vector2i(chunk.ChunkSize - 1, index.Y), out neighborNode))
                        {
                            chunkNode.Neighbors.Add(neighborNode);
                            neighborNode.Neighbors.Add(chunkNode);
                        }
                    }

                    if (index.Y == 0)
                    {
                        // Check South
                        if (_maps.TryGetChunk(gridEuid, grid, new Vector2i(chunk.Indices.X, chunk.Indices.Y - 1), out neighborChunk) &&
                            TryGetNode(gridEuid, neighborChunk, new Vector2i(index.X, chunk.ChunkSize - 1), out neighborNode))
                        {
                            chunkNode.Neighbors.Add(neighborNode);
                            neighborNode.Neighbors.Add(chunkNode);
                        }
                    }

                    if (index.X == chunk.ChunkSize - 1)
                    {
                        // Check East
                        if (_maps.TryGetChunk(gridEuid, grid, new Vector2i(chunk.Indices.X + 1, chunk.Indices.Y), out neighborChunk) &&
                            TryGetNode(gridEuid, neighborChunk, new Vector2i(0, index.Y), out neighborNode))
                        {
                            chunkNode.Neighbors.Add(neighborNode);
                            neighborNode.Neighbors.Add(chunkNode);
                        }
                    }

                    if (index.Y == chunk.ChunkSize - 1)
                    {
                        // Check North
                        if (_maps.TryGetChunk(gridEuid, grid, new Vector2i(chunk.Indices.X, chunk.Indices.Y + 1), out neighborChunk) &&
                            TryGetNode(gridEuid, neighborChunk, new Vector2i(index.X, 0), out neighborNode))
                        {
                            chunkNode.Neighbors.Add(neighborNode);
                            neighborNode.Neighbors.Add(chunkNode);
                        }
                    }
                }
            }

            return group;
        }

        /// <summary>
        /// Checks for grid split with 1 chunk updated.
        /// </summary>
        internal override void CheckSplit(EntityUid gridEuid, MapChunk chunk, List<Box2i> rectangles, MapGridComponent? grid = null)
        {
            if (_isSplitting || !CanHaveSplitNodes(gridEuid))
                return;

            var nodes = new HashSet<ChunkSplitNode>();
            if (chunk.FilledTiles == 0)
                Cleanup(gridEuid, chunk, nodes);
            else
                GenerateSplitNode(gridEuid, chunk, nodes, grid);

            CheckSplits(gridEuid, nodes, grid);
        }

        /// <summary>
        /// Checks for grid split with many chunks updated.
        /// </summary>
        internal override void CheckSplit(EntityUid gridEuid, Dictionary<MapChunk, List<Box2i>> mapChunks, List<MapChunk> removedChunks, MapGridComponent? grid = null)
        {
            if (_isSplitting || !CanHaveSplitNodes(gridEuid))
                return;

            // Neighbouring chunks can dirty the same node. Accumulate directly
            // in one set instead of allocating and merging one set per chunk.
            var nodes = new HashSet<ChunkSplitNode>();
            foreach (var chunk in removedChunks)
                Cleanup(gridEuid, chunk, nodes);

            foreach (var chunk in mapChunks.Keys)
                GenerateSplitNode(gridEuid, chunk, nodes, grid);

            // A later chunk may have removed one of the earlier neighbours.
            nodes.RemoveWhere(static node => node.Indices.Count == 0);
            CheckSplits(gridEuid, nodes, grid);
        }

        private bool CanHaveSplitNodes(EntityUid uid)
        {
            return SplitAllowed && !_mapQuery.HasComponent(uid);
        }

        private void GenerateSplitNode(EntityUid gridEuid, MapChunk chunk,
            HashSet<ChunkSplitNode> dirtyNodes, MapGridComponent? grid)
        {
            Cleanup(gridEuid, chunk, dirtyNodes);
            DebugTools.Assert(chunk.FilledTiles > 0);

            grid ??= _gridQuery.GetComponent(gridEuid);
            var group = CreateNodes(gridEuid, grid, chunk);
            EnsureComp<GridSplitNodeComponent>(gridEuid).Nodes[chunk.Indices] = group;

            foreach (var chunkNode in group.Nodes)
            {
                dirtyNodes.Add(chunkNode);
            }
        }

        /// <summary>
        /// Tries to get the relevant split node from a neighbor chunk.
        /// </summary>
        private bool TryGetNode(EntityUid gridEuid, MapChunk chunk, Vector2i index, [NotNullWhen(true)] out ChunkSplitNode? node)
        {
            if (!_splitNodeQuery.TryGetComponent(gridEuid, out var splitComp) ||
                !splitComp.Nodes.TryGetValue(chunk.Indices, out var neighborGroup))
            {
                node = null;
                return false;
            }

            foreach (var neighborNode in neighborGroup.Nodes)
            {
                if (!neighborNode.Contains(index)) continue;
                node = neighborNode;
                return true;
            }

            node = null;
            return false;
        }

        private void Cleanup(EntityUid gridEuid, MapChunk chunk, HashSet<ChunkSplitNode> dirtyNodes)
        {
            if (!_splitNodeQuery.TryGetComponent(gridEuid, out var splitComp) ||
                !splitComp.Nodes.TryGetValue(chunk.Indices, out var group))
            {
                return;
            }

            foreach (var node in group.Nodes)
            {
                // Most important thing is updating our neighbor nodes.
                foreach (var neighbor in node.Neighbors)
                {
                    neighbor.Neighbors.Remove(node);
                    // If neighbor is on a different chunk mark it for checking connections later.
                    if (neighbor.Group.Equals(group)) continue;
                    dirtyNodes.Add(neighbor);
                }

                node.Indices.Clear();
                node.Neighbors.Clear();
            }

            splitComp.Nodes.Remove(chunk.Indices);
        }

        private static Vector2i GetSplitTileOffset(HashSet<ChunkSplitNode> nodes)
        {
            var min = new Vector2i(int.MaxValue, int.MaxValue);
            var max = new Vector2i(int.MinValue, int.MinValue);

            foreach (var node in nodes)
            {
                var offset = node.Group.Chunk.Indices * node.Group.Chunk.ChunkSize;

                foreach (var index in node.GetTileIndices())
                {
                    var tile = offset + index;
                    min = new Vector2i(Math.Min(min.X, tile.X), Math.Min(min.Y, tile.Y));
                    max = new Vector2i(Math.Max(max.X, tile.X), Math.Max(max.Y, tile.Y));
                }
            }

            return new Vector2i(
                FloorDiv(min.X + max.X + 1, 2),
                FloorDiv(min.Y + max.Y + 1, 2));
        }

        private static int FloorDiv(int value, int divisor)
        {
            var result = value / divisor;
            var remainder = value % divisor;

            return remainder != 0 && (remainder < 0) != (divisor < 0)
                ? result - 1
                : result;
        }

        private struct NeighborEnumerator
        {
            private MapChunk _chunk;
            private Vector2i _index;
            private int _count = -1;

            public NeighborEnumerator(MapChunk chunk, Vector2i index)
            {
                _chunk = chunk;
                _index = index;
            }

            public bool MoveNext([NotNullWhen(true)] out Vector2i? neighbor)
            {
                _count++;

                // Just go through S E N W
                switch (_count)
                {
                    case 0:
                        if (_index.Y == 0) break;
                        neighbor = new Vector2i(_index.X, _index.Y - 1);
                        return true;
                    case 1:
                        if (_index.X == _chunk.ChunkSize - 1) break;
                        neighbor = new Vector2i(_index.X + 1, _index.Y);
                        return true;
                    case 2:
                        if (_index.Y == _chunk.ChunkSize - 1) break;
                        neighbor = new Vector2i(_index.X, _index.Y + 1);
                        return true;
                    case 3:
                        if (_index.X == 0) break;
                        neighbor = new Vector2i(_index.X - 1, _index.Y);
                        return true;
                    default:
                        neighbor = null;
                        return false;
                }

                return MoveNext(out neighbor);
            }
        }
    }
}

/// <summary>
///     Event raised on a grid after it has been split but before the old grid has been cleaned up.
/// </summary>
[ByRefEvent]
public readonly struct PostGridSplitEvent
{
    /// <summary>
    ///     The grid it was part of previously.
    /// </summary>
    public readonly EntityUid OldGrid;

    /// <summary>
    ///     The grid that has been split.
    /// </summary>
    public readonly EntityUid Grid;

    public PostGridSplitEvent(EntityUid oldGrid, EntityUid grid)
    {
        OldGrid = oldGrid;
        Grid = grid;
    }
}

/// <summary>
///     Event raised on a grid that has been split into multiple grids.
/// </summary>
[ByRefEvent]
public readonly struct GridSplitEvent
{
    /// <summary>
    ///     Contains the IDs of the newly created grids.
    /// </summary>
    public readonly EntityUid[] NewGrids;

    /// <summary>
    ///     The grid that has been split.
    /// </summary>
    public readonly EntityUid Grid;

    public GridSplitEvent(EntityUid[] newGrids, EntityUid grid)
    {
        NewGrids = newGrids;
        Grid = grid;
    }
}
