using System;
using System.Diagnostics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Partial class for handling entity events (move, deletion, etc)
internal sealed partial class PvsSystem
{
    private void OnEntityMove(ref MoveEvent ev)
    {
        if (ev.OnlyRotation)
            return;

        UpdatePosition(ev.Entity.Owner, ev.Entity.Comp1, ev.Entity.Comp2, ev.OldPosition.EntityId);
    }

    private void OnTransformStartup(EntityUid uid, TransformComponent component, ref TransformStartupEvent args)
    {
        if (component.ParentUid == EntityUid.Invalid)
            return;

        UpdatePosition(uid, component, MetaData(uid), EntityUid.Invalid);
    }

    private void OnEntityTerminating(ref EntityTerminatingEvent ev)
    {
        var meta = ev.Entity.Comp;
        if (_slices.Count != 0)
            _slices.Remove(ev.Entity.Owner);

        _deletions.Enqueue((_gameTiming.CurTick, meta.NetEntity));
        AddSessionDeletion(meta);
        RemoveEntityFromChunk(ev.Entity.Owner, meta);
    }

    // Keep a bounded, ordered batch. Indices remain assigned until long after
    // this tick. Flush before changing the session set or clearing visibility.
    private const int DeletionBatchSize = 512;
    private (GameTick Tick, NetEntity Entity, PvsIndex Index)[]? _deletionBatch;
    private int _deletionCount;
    private bool _batchDeletions;

    private void FlushSessionDeletions()
    {
        if (_deletionCount == 0)
            return;

        var records = _deletionBatch.AsSpan(0, _deletionCount);
        foreach (var session in _sessions)
        {
            var data = session.DataMemory.GetSpan();
            if (data.IsEmpty)
                continue;

            var all = session.SentUnculled;
            var history = session.DeletionHistory;
            foreach (var (tick, entity, index) in records)
            {
                if (all || (index != PvsIndex.Invalid && data[index.Index].LastSeen != GameTick.Zero))
                    history.Enqueue((tick, entity));
            }
        }

        _deletionCount = 0;
    }

    private void AddSessionDeletion(MetaDataComponent meta)
    {
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (_sessions == null || _sessions.Length == 0)
            return;

        var index = meta.PvsData;
        if (_batchDeletions || _deletionCount != 0)
        {
            _deletionBatch ??= new (GameTick, NetEntity, PvsIndex)[DeletionBatchSize];
            _deletionBatch[_deletionCount++] = (_gameTiming.CurTick, meta.NetEntity, index);
            if (_deletionCount == DeletionBatchSize)
                FlushSessionDeletions();
            return;
        }

        foreach (var session in _sessions)
        {
            // ProcessDisconnections can release a session between the last
            // snapshot and a map unload, before CacheSessionData replaces it.
            if (session.DataMemory.CurrentSize == 0)
                continue;
            if (!session.SentUnculled
                && (index == PvsIndex.Invalid || session.DataMemory.GetRef(index.Index).LastSeen == GameTick.Zero))
            {
                continue;
            }

            session.DeletionHistory.Enqueue((_gameTiming.CurTick, meta.NetEntity));
        }
    }

    private void UpdatePosition(EntityUid uid, TransformComponent xform, MetaDataComponent meta, EntityUid oldParent)
    {
        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            DebugTools.AssertNull(meta.LastPvsLocation);
            return;
        }

        if (_slices.Count != 0 && xform.ParentUid != oldParent)
            RefreshSlice(uid, InheritedSlice(xform.ParentUid));

        // GridUid is only set after init.
        if (!xform._gridInitialized)
            _transform.InitializeGridUid(uid, xform);

        if (xform.GridUid == uid)
            return;

        DebugTools.Assert(!HasComp<MapGridComponent>(uid));
        DebugTools.Assert(!HasComp<MapComponent>(uid));

        if (oldParent != xform.ParentUid)
        {
            HandleParentChange(uid, xform, meta);
            return;
        }

        if (xform.ParentUid != xform.GridUid && xform.ParentUid != xform.MapUid)
            return;

        var location = new PvsChunkLocation(xform.ParentUid, GetChunkIndices(xform._localPosition));
        if (meta.LastPvsLocation == location)
            return;

        RemoveEntityFromChunk(uid, meta);
        AddEntityToChunk(uid, meta, location);
    }

    private void HandleParentChange(EntityUid uid, TransformComponent xform, MetaDataComponent meta)
    {
        RemoveEntityFromChunk(uid, meta);

        // moving to null space?
        if (xform.ParentUid == EntityUid.Invalid || xform.ParentUid == uid)
            return;

        var newRoot = (xform.GridUid ?? xform.MapUid);
        if (newRoot == null)
        {
            AssertNullspace(xform.ParentUid);
            return;
        }

        // If directly parented to the chunk, add as a direct child.
        if (xform.ParentUid == newRoot)
        {
            var location = new PvsChunkLocation(newRoot.Value, GetChunkIndices(xform._localPosition));
            AddEntityToChunk(uid, meta, location);
            return;
        }

        // Else, mark the new parent's last chunk as dirty. Null implies it is already dirty.
        if (MetaData(xform.ParentUid).LastPvsLocation is { } loc)
            DirtyChunk(loc);
    }

    [Conditional("DEBUG")]
    private void AssertNullspace(EntityUid uid)
    {
        if (uid == EntityUid.Invalid || !_xformQuery.TryGetComponent(uid, out var xform))
            return;

        DebugTools.AssertNull(xform.GridUid);
        DebugTools.AssertNull(xform.MapUid);
        AssertNullspace(xform.ParentUid);
    }

    internal void SyncMetadata(MetaDataComponent meta)
    {
        if (meta.PvsData == PvsIndex.Invalid)
            return;

        ref var ptr = ref _metadataMemory.GetRef(meta.PvsData.Index);
        ptr.VisMask = meta.VisibilityMask;
        ptr.LifeStage = meta.EntityLifeStage;
    }
}
