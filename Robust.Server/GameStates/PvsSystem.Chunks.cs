using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Server.DataMetrics;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling PVS chunks.
internal sealed partial class PvsSystem
{
    public const float ChunkSize = ChunkEntitySystem.ChunkSize;

    private readonly Dictionary<PvsChunkLocation, PvsChunk> _chunks = new();
    private long _chunkRevision;
    private readonly List<PvsChunk> _dirtyChunks = new(64);
    private readonly List<PvsChunk> _cleanChunks = new(64);

    /// <summary>
    /// Lookup of every chunk entity uid to its corresponding pvschunklocation.
    /// </summary>
    private readonly Dictionary<EntityUid, PvsChunkLocation> _chunkEntityLocations = new();

    // Store chunks grouped by the root node, for when maps/grids get deleted.
    private readonly Dictionary<EntityUid, HashSet<PvsChunkLocation>> _chunkSets = new();

    private List<Entity<MapGridComponent>> _grids = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2i GetChunkIndices(Vector2 coordinates) => (coordinates / ChunkSize).Floored();

    /// <summary>
    /// Iterate over all visible chunks and, if necessary, re-construct their list of entities.
    /// </summary>
    private void UpdateDirtyChunks(int index)
    {
        var chunk = _dirtyChunks[index];
        DebugTools.Assert(chunk.Dirty);
        DebugTools.Assert(chunk.UpdateQueued);

        if (!chunk.PopulateContents(_metaQuery, _xformQuery))
            return; // Failed to populate a dirty chunk.

        UpdateChunkPosition(chunk);
    }

    private void UpdateCleanChunks()
    {
        foreach (var chunk in CollectionsMarshal.AsSpan(_cleanChunks))
        {
            UpdateChunkPosition(chunk);
        }
    }

    /// <summary>
    /// Update a chunk's world position. This is used to prioritize sending chunks that a closer to players.
    /// </summary>
    private void UpdateChunkPosition(PvsChunk chunk)
    {
        if (_denseChunks && chunk.ViewerCount >= 4 && chunk.Contents.Count >= PvsDenseChunk.BlockSize)
        {
            var dense = chunk.Dense ?? new PvsDenseChunk();
            chunk.Dense = null;
            dense.Prepare(chunk, _metadataMemory.GetSpan());
            chunk.Dense = dense;
        }
        else
        {
            chunk.Dense = null;
        }

        if (chunk.Root.Comp == null
            || chunk.Map.Comp == null
            || chunk.Root.Comp.EntityLifeStage >= EntityLifeStage.Terminating
            || chunk.Map.Comp.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            Log.Error($"Encountered deleted root while updating pvs chunk positions. Root: {ToPrettyString(chunk.Root, chunk.Root)}. Map: {ToPrettyString(chunk.Map, chunk.Map)}" );
            return;
        }

        var xform = Transform(chunk.Root);
        DebugTools.AssertEqual(chunk.Map.Owner, xform.MapUid);
        chunk.InvWorldMatrix = xform.InvLocalMatrix;
        var worldPos = Vector2.Transform(chunk.Centre, xform.LocalMatrix);
        chunk.Position = new(worldPos, xform.MapID);
        chunk.UpdateQueued = false;
    }

    /// <summary>
    /// Update the list of all currently visible chunks.
    /// </summary>
    internal void GetVisibleChunks()
    {
        using var _ = new ServerTimer(ChunksTime);

        DebugTools.Assert(!_chunks.Values.Any(x=> x.UpdateQueued));
        _dirtyChunks.Clear();
        _cleanChunks.Clear();
        foreach (var session in _sessions)
        {
            session.Chunks.Clear();
            session.ChunkSet.Clear();
            CollectViewers(session);
        }
        DebugTools.Assert(_dirtyChunks.ToHashSet().Count == _dirtyChunks.Count);
        DebugTools.Assert(_cleanChunks.ToHashSet().Count == _cleanChunks.Count);
    }

    /// <summary>
    /// Get the chunks visible to a single entity and add them to a player's set of visible chunks.
    /// </summary>
    private void AddViewer(PvsSession session, EntityUid uid)
    {
        var transform = _xformQuery.GetComponent(uid);
        var slice = _slices.Count == 0 ? 0 : InheritedSlice(uid);
        if (slice == 0)
            slice = 1;
        if (session.Viewers.Count == 0)
            session.ViewSlice = slice;
        else if (slice != session.ViewSlice)
            (session.ExtraSlices ??= new()).Add(slice);
        var eye = _eyeQuery.CompOrNull(uid);
        var scale = eye?.PvsScale ?? 1f;
        var viewPos = _transform.GetWorldPosition(transform) + (eye?.Offset ?? Vector2.Zero);
        if (eye != null)
            session.VisMask |= eye.VisibilityMask;

        // Snapshot each eye once on the game thread. The worker ranks chunks using
        // exactly the same world position, including the offset on a moving grid.
        session.Viewers.Add((uid, new(viewPos, transform.MapID), MathF.Max(scale, 0.1f)));
        if (transform.MapUid is not { } map)
            return;

        var range = Math.Max(_priorityViewSize * scale, 1f) / 2f;
        var chunks = session.ChunkSet;
        var cache = session.ViewCache;
        CollectWindow(map, viewPos, range, chunks, cache?.Map);

        // Always query intersecting grids, including when a stationary viewer
        // is approached by a moving shuttle.
        _grids.Clear();
        var rangeVec = new Vector2(range);
        var box = new Box2(viewPos - rangeVec, viewPos + rangeVec);
        _maps.FindGridsIntersecting(map, box, ref _grids, approx: true, includeMap: false);
        var gridWindow = cache != null && _grids.Count == 1
            ? cache.Grid ??= new PvsViewCache.Window()
            : null;
        if (cache != null && gridWindow == null)
            cache.Grid = null;
        foreach (var (grid, _) in _grids)
        {
            var localPos = Vector2.Transform(viewPos, _transform.GetInvWorldMatrix(grid));
            CollectWindow(grid, localPos, range, chunks, gridWindow);
        }
    }

    private void CollectWindow(EntityUid root, Vector2 position, float range, HashSet<PvsChunk> chunks,
        PvsViewCache.Window? window)
    {
        if (window != null && window.Refresh(root, position, range, _chunkRevision, _chunks))
        {
            foreach (var chunk in window.Present)
                QueueChunk(chunk, chunks);
            return;
        }

        var enumerator = new ChunkIndicesEnumerator(position, range, ChunkSize);
        while (enumerator.MoveNext(out var indices))
        {
            if (_chunks.TryGetValue(new PvsChunkLocation(root, indices.Value), out var chunk))
                QueueChunk(chunk, chunks);
        }
    }

    private void QueueChunk(PvsChunk chunk, HashSet<PvsChunk> chunks)
    {
        if (!chunks.Add(chunk))
            return;
        if (chunk.UpdateQueued)
        {
            chunk.ViewerCount++;
            return;
        }

        chunk.ViewerCount = 1;
        chunk.UpdateQueued = true;
        (chunk.Dirty ? _dirtyChunks : _cleanChunks).Add(chunk);
    }

    /// <summary>
    /// Get all viewers for a given session. This is required to get a list of visible chunks.
    /// </summary>
    private void CollectViewers(PvsSession data)
    {
        data.Viewers.Clear();
        data.ViewSlice = 1;
        data.ExtraSlices?.Clear();
        data.VisMask = EyeComponent.DefaultVisibilityMask;
        var session = data.Session;
        if (_viewCacheEnabled && session.AttachedEntity != null && session.ViewSubscriptions.Count == 0)
            data.ViewCache ??= new PvsViewCache();
        else
            data.ViewCache = null;
        if (session.Status != SessionStatus.InGame)
            return;

        // Always prioritize the attached eye, even when it is also subscribed.
        var attached = session.AttachedEntity;
        if (attached is { } local)
            AddViewer(data, local);

        foreach (var uid in session.ViewSubscriptions)
        {
            if (uid != attached)
                AddViewer(data, uid);
        }
    }

    private void ProcessVisibleChunks()
    {
        using var _ = new ServerTimer(UpdateChunksTime);
        if (_dirtyChunks.Count == 0)
        {
            UpdateCleanChunks();
            CacheGlobalOverrides();
            return;
        }

        var task = _parallelMgr.Process(_chunkJob, _chunkJob.Count);

        UpdateCleanChunks();
        CacheGlobalOverrides();

        task.WaitOne();
    }

    /// <summary>
    /// Variant of <see cref="ProcessVisibleChunks"/> that isn't multithreaded.
    /// </summary>
    internal void ProcessVisibleChunksSequential()
    {
        for (var i = 0; i < _dirtyChunks.Count; i++)
        {
            UpdateDirtyChunks(i);
        }
        UpdateCleanChunks();
        CacheGlobalOverrides();
    }

    /// <summary>
    /// Add an entity to the set of entities that are directly attached to a chunk and mark the chunk as dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddEntityToChunk(EntityUid uid, MetaDataComponent meta, PvsChunkLocation location)
    {
        DebugTools.Assert(meta.EntityLifeStage < EntityLifeStage.Terminating);
        ref var chunk = ref CollectionsMarshal.GetValueRefOrAddDefault(_chunks, location, out var existing);
        if (!existing)
        {
            chunk = _chunkPool.Get();
            try
            {
                chunk.Initialize(location, _metaQuery, _xformQuery);
            }
            catch (Exception)
            {
                _chunks.Remove(location);
                throw;
            }
            _chunkRevision++;
            _chunkSets.GetOrNew(location.Uid).Add(location);
        }

        chunk!.MarkDirty();
        chunk.Children.Add(uid);
        meta.LastPvsLocation = location;
    }

    /// <summary>
    /// Remove an entity from a chunk and mark it as dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveEntityFromChunk(EntityUid uid, MetaDataComponent meta)
    {
        if (meta.LastPvsLocation is not {} old)
            return;

        meta.LastPvsLocation = null;
        if (!_chunks.TryGetValue(old, out var chunk))
            return;

        chunk.MarkDirty();
        chunk.Children.Remove(uid);
        if (chunk.Children.Count > 0 || chunk.AttachedChunkEntity != null)
            return;

        _chunkRevision++;
        _chunks.Remove(old);
        _chunkPool.Return(chunk);
        _chunkSets[old.Uid].Remove(old);
    }

    private void OnChunkEntityAdded(ref ChunkEntityAddedEvent ev)
    {
        AddChunkEntityToChunk(ev.Entity, ev.Root, ev.Chunk);
    }

    private void OnChunkEntityRemoved(ref ChunkEntityRemovedEvent ev)
    {
        RemoveChunkEntityFromChunk(ev.Entity);
    }

    private void AddChunkEntityToChunk(EntityUid uid, EntityUid root, Vector2i chunkIndices)
    {
        if (!_metaQuery.TryGetComponent(uid, out var meta))
            throw new ArgumentException($"Chunk entity {uid} does not have metadata.", nameof(uid));

        DebugTools.Assert(meta.EntityLifeStage < EntityLifeStage.Terminating);
        DebugTools.Assert(!_chunkEntityLocations.ContainsKey(uid));

        var location = new PvsChunkLocation(root, chunkIndices);
        AddChunkEntityToPvsChunk(uid, location);

        _chunkEntityLocations[uid] = location;
        _metadataMemory.GetRef(meta.PvsData.Index).IsChunkEntity = true;
    }

    private void AddChunkEntityToPvsChunk(EntityUid uid, PvsChunkLocation location)
    {
        ref var chunk = ref CollectionsMarshal.GetValueRefOrAddDefault(_chunks, location, out var existing);
        if (!existing)
        {
            chunk = _chunkPool.Get();
            try
            {
                chunk.Initialize(location, _metaQuery, _xformQuery);
            }
            catch (Exception)
            {
                _chunks.Remove(location);
                throw;
            }

            _chunkRevision++;
            _chunkSets.GetOrNew(location.Uid).Add(location);
        }

        if (chunk!.AttachedChunkEntity is { } attached && attached != uid)
            throw new InvalidOperationException($"PVS chunk {location} already has chunk entity {ToPrettyString(attached)} attached while adding {ToPrettyString(uid)}.");

        chunk.MarkDirty();
        chunk.AttachedChunkEntity = uid;
    }

    private void RemoveChunkEntityFromChunk(EntityUid uid)
    {
        if (!_chunkEntityLocations.Remove(uid, out var location))
            return;

        if (_metaQuery.TryGetComponent(uid, out var meta) && meta.PvsData != PvsIndex.Invalid)
            _metadataMemory.GetRef(meta.PvsData.Index).IsChunkEntity = false;

        RemoveChunkEntityFromPvsChunk(uid, location);
    }

    private void RemoveChunkEntityFromPvsChunk(EntityUid uid, PvsChunkLocation old)
    {
        if (!_chunks.TryGetValue(old, out var chunk))
            return;

        if (chunk.AttachedChunkEntity != uid)
            return;

        chunk.MarkDirty();
        chunk.AttachedChunkEntity = null;
        if (chunk.Children.Count > 0)
            return;

        _chunkRevision++;
        _chunks.Remove(old);
        _chunkPool.Return(chunk);
        if (_chunkSets.TryGetValue(old.Uid, out var locations))
            locations.Remove(old);
    }

    /// <summary>
    /// Mark a chunk as dirty.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DirtyChunk(PvsChunkLocation location)
    {
        if (_chunks.TryGetValue(location, out var chunk))
            chunk.MarkDirty();
    }

    /// <summary>
    /// Mark all chunks as dirty.
    /// </summary>
    private void DirtyAllChunks()
    {
        foreach (var chunk in _chunks.Values)
        {
            chunk.MarkDirty();
        }
    }

    private void OnGridRemoved(GridRemovalEvent ev)
    {
        RemoveRoot(ev.EntityUid);
    }

    private void OnMapChanged(MapRemovedEvent ev)
    {
        RemoveRoot(ev.Uid);
    }

    private void RemoveRoot(EntityUid root)
    {
        if (!_chunkSets.Remove(root, out var locations))
        {
            DebugTools.Assert(_chunks.Values.All(x => x.Map.Owner != root && x.Root.Owner != root));
            return;
        }

        DebugTools.Assert(_chunks.Values.All(x => locations.Contains(x.Location) || x.Root.Owner != root));

        _chunkRevision++;
        foreach (var loc in locations)
        {
            if (_chunks.Remove(loc, out var chunk))
            {
                if (chunk.AttachedChunkEntity is { } chunkEntity)
                {
                    if (_chunkEntityLocations.TryGetValue(chunkEntity, out var chunkLocation) &&
                        chunkLocation == loc)
                    {
                        _chunkEntityLocations.Remove(chunkEntity);
                    }

                    if (_metaQuery.TryGetComponent(chunkEntity, out var meta) && meta.PvsData != PvsIndex.Invalid)
                        _metadataMemory.GetRef(meta.PvsData.Index).IsChunkEntity = false;
                }

                _chunkPool.Return(chunk);
            }
        }
        DebugTools.Assert(_chunks.Values.All(x => x.Map.Owner != root && x.Root.Owner != root));
    }

    internal void GridParentChanged(Entity<TransformComponent, MetaDataComponent> grid)
    {
        if (!_chunkSets.TryGetValue(grid.Owner, out var locations))
        {
            DebugTools.Assert(_chunks.Values.All(x => x.Root.Owner != grid.Owner));
            return;
        }

        DebugTools.Assert(_chunks.Values.All(x => locations.Contains(x.Location) || x.Root.Owner != grid.Owner));
        if (grid.Comp1.MapUid is not { } map || !TryComp(map, out MetaDataComponent? meta))
        {
            if (grid.Comp1.MapUid != null && grid.Comp2.EntityLifeStage < EntityLifeStage.Terminating)
                Log.Error($"Grid {ToPrettyString(grid)} has no map?");
            RemoveRoot(grid.Owner);
            return;
        }

        var newMap = new Entity<MetaDataComponent>(map, meta);
        foreach (var loc in locations)
        {
            if (_chunks.TryGetValue(loc, out var chunk))
                chunk.Map = newMap;
        }
    }
}
