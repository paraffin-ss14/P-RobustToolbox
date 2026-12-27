using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Map.Components;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains functions for adding entities to a the collections of entities that are getting sent to
// a player this tick..
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Iterate over chunks that are visible to a player and add entities to the game-state.
    /// </summary>
    private void AddPvsChunks(PvsSession pvsSession)
    {
        var checkedPrefix = false;
        foreach (var (chunk, distance) in CollectionsMarshal.AsSpan(pvsSession.Chunks))
        {
            if (AddPvsChunk(chunk, distance, pvsSession, ref checkedPrefix))
                break;
        }
    }

    /// <summary>
    /// Add all entities on a given PVS chunk to a clients game-state.
    /// </summary>
    /// <returns>True when no further chunk can add any entities this tick.</returns>
    private bool AddPvsChunk(PvsChunk chunk, float distance, PvsSession session, ref bool checkedPrefix)
    {
        // Each root nodes should simply be a map or a grid entity.
        DebugTools.Assert(Exists(chunk.Root), $"Chunk root does not exist!");
        DebugTools.Assert(Exists(chunk.Map), $"Map does not exist!.");
        DebugTools.Assert(HasComp<MapComponent>(chunk.Root) || HasComp<MapGridComponent>(chunk.Root));

        var fromTick = session.FromTick;

        // Send the map.
        if (!AddEntity(session, chunk.Map, fromTick))
            return false;

        // Send the grid
        if (chunk.Map.Owner != chunk.Root.Owner && !AddEntity(session, chunk.Root, fromTick))
            return false;

        // Get the number of entities to send (i.e., basic LOD restrictions)
        // We add chunk-size here so that its consistent with the normal PVS range setting.
        // I.e., distance here is the Chebyshev distance to the centre of each chunk, but the normal pvs range only
        // required that the chunk be touching the box, not the centre.
        var count = distance <=  (_viewSize + ChunkSize) / 2
            ? chunk.Contents.Count
            : chunk.LodCounts[0];

        var toTick = _gameTiming.CurTick;
        var span = CollectionsMarshal.AsSpan(chunk.Contents)[..count];
        if (chunk.Dense is { } dense && count >= PvsDenseChunk.BlockSize)
        {
            var history = session.ToSend!;
            var data = session.DataMemory.GetSpan();
            var previous = toTick - 1;
            var offset = 0;
            const int size = PvsDenseChunk.BlockSize;
            for (; offset <= count - size; offset += size)
            {
                // With no budget, only entities sent last tick can still be added.
                // Compare exact indices, including all forced and overridden entities.
                // Once the prefix differs, appending more cannot fix it.
                if (!checkedPrefix && session.Budget.Exhausted && session.LastSent is { } last &&
                    history.Count >= last.PreviouslySent.Indices.Length)
                {
                    checkedPrefix = true;
                    if (last.PreviouslySent.MatchesPrefix(history))
                        return true;
                }

                var (mask, modified) = dense.Blocks[offset / size];
                var end = offset + size;
                var i = offset;
                if (modified <= fromTick && (mask & session.VisMask) == mask && fromTick != GameTick.Zero)
                {
                    // The chunk is unchanged for this baseline. Only the player's
                    // own visibility and ack history can still require a state.
                    for (; i < end; i++)
                    {
                        var index = dense.Indices[i];
                        ref var entry = ref data[index.Index];
                        if (entry.LastSeen != previous || entry.EntityLastAcked != fromTick ||
                            entry.LastLeftView >= fromTick)
                            break;
                        entry.LastSeen = toTick;
                        history.Add(index);
                    }
                }
                if (i < end)
                    AddChunkRange(span[i..end], session, fromTick, toTick);
            }
            span = span[offset..];
        }

        if (!span.IsEmpty)
            AddChunkRange(span, session, fromTick, toTick);
        return false;
    }

    private void AddChunkRange(Span<PvsChunk.ChunkEntity> span, PvsSession session, GameTick fromTick, GameTick toTick)
    {
        var mask = session.VisMask;
        var previous = toTick - 1;
        var history = session.ToSend!;
        var metadata = _metadataMemory.GetSpan();
        var memory = session.DataMemory.GetSpan();
        foreach (ref var ent in span)
        {
            ref var meta = ref metadata[ent.Ptr.Index];
            meta.Validate(ent.Meta);
            if ((mask & meta.VisMask) != meta.VisMask || !session.SeesSlice(meta.Slice))
                continue;

            // A continuously visible, acknowledged entity with no changes
            // only needs to extend the send history. LastLeftView < fromTick
            // also excludes a zero baseline (including full-state requests).
            ref var data = ref memory[ent.Ptr.Index];
            if (data.LastSeen == previous && data.EntityLastAcked == fromTick &&
                data.LastLeftView < fromTick && meta.LastModifiedTick <= fromTick &&
                meta.LifeStage < EntityLifeStage.Terminating)
            {
                data.LastSeen = toTick;
                history.Add(ent.Ptr);
                continue;
            }

            AddEntity(session, ref ent, ref meta, fromTick, toTick);
        }
    }

    /// <summary>
    /// Attempt to add an entity to the to-send lists, while respecting pvs budgets.
    /// </summary>
    private void AddEntity(PvsSession session, ref PvsChunk.ChunkEntity ent, ref PvsMetadata meta,
        GameTick fromTick, GameTick toTick)
    {
        DebugTools.Assert(fromTick < toTick);
        ref var data = ref session.DataMemory.GetRef(ent.Ptr.Index);

        if (data.LastSeen == toTick)
            return;

        if (meta.LifeStage >= EntityLifeStage.Terminating)
        {
            Log.Error($"Attempted to send deleted entity: {ToPrettyString(ent.Uid)}, Meta lifestage: {ent.Meta.EntityLifeStage}, PVS lifestage: {meta.LifeStage}.\n{Environment.StackTrace}");
            return;
        }

        var (entered, budgetExceeded) = IsEnteringPvsRange(ref data, fromTick, toTick, ref session.Budget);

        if (budgetExceeded)
            return;

        data.LastSeen = toTick;
        session.ToSend!.Add(ent.Ptr);

        if (session.RequestedFull)
        {
            var state = GetFullEntityState(session.Session, ent.Uid, ent.Meta);
            session.States.Add(state);
            return;
        }

        if (entered)
        {
            var state = GetEntityState(session.Session, ent.Uid, data.EntityLastAcked, ent.Meta);
            session.States.Add(state);
            return;
        }

        if (meta.LastModifiedTick <= fromTick)
            return;

        var entState = GetEntityState(session.Session, ent.Uid, fromTick , ent.Meta);

        if (!entState.Empty)
            session.States.Add(entState);
        else
            ReturnEntityState(entState);
    }

    /// <summary>
    /// Attempt to add an entity to the to-send lists, while respecting pvs budgets.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AddEntity(PvsSession session, Entity<MetaDataComponent> entity, GameTick fromTick)
    {
        var toTick = _gameTiming.CurTick;
        DebugTools.Assert(fromTick < toTick);
        ref var data = ref session.DataMemory.GetRef(entity.Comp.PvsData.Index);

        if (data.LastSeen == toTick)
            return true;

        var (entered, budgetExceeded) = IsEnteringPvsRange(ref data, fromTick, toTick, ref session.Budget);

        if (budgetExceeded)
            return false;

        var (uid, meta) = entity;

        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (meta == null)
        {
            Log.Error($"Encountered null metadata in EntityData. Entity: {ToPrettyString(uid)}");
            return false;
        }

        if (meta.EntityLifeStage >= EntityLifeStage.Terminating)
        {
            // This can happen if some entity was some removed from it's parent while that parent was being deleted.
            // As a result the entity was marked for deletion but was never actually properly deleted.

            bool queued;
            lock (_toDelete)
            {
                queued = EntityManager.IsQueuedForDeletion(uid) || _toDelete.Contains(uid);
                if (!queued)
                    _toDelete.Add(uid);
            }

            var rep = new EntityStringRepresentation(entity);
            Log.Error($"Attempted to add a deleted entity to PVS send set: '{rep}'. Deletion queued: {queued}. Trace:\n{Environment.StackTrace}");
            return false;
        }

        data.LastSeen = toTick;
        session.ToSend!.Add(entity.Comp.PvsData);

        // TODO PVS PERFORMANCE
        // Investigate whether its better to defer actually creating the entity state & populating session.States here?
        // I.e., should be be constructing the to-send list & to-get-states lists, and then separately getting all states
        // after we have gotten all entities? If the CPU can focus on only processing data in session.DataMemory without
        // having to access miscellaneous component info, maybe it will be faster?
        // Though for that to work I guess it also has to avoid accessing the metadata component's lifestage?

        if (session.RequestedFull)
        {
            var state = GetFullEntityState(session.Session, uid, meta);
            session.States.Add(state);
            return true;
        }

        if (entered)
        {
            var state = GetEntityState(session.Session, uid, data.EntityLastAcked, meta);
            session.States.Add(state);
            return true;
        }

        if (meta.EntityLastModifiedTick <= fromTick)
            return true;

        var entState = GetEntityState(session.Session, uid, fromTick , meta);

        if (!entState.Empty)
            session.States.Add(entState);
        else
            ReturnEntityState(entState);

        return true;
    }

    /// <summary>
    /// This method figures out whether a given entity is currently entering a player's PVS range.
    /// This method will also check that the player's PVS entry budget is not being exceeded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (bool Entering, bool BudgetExceeded) IsEnteringPvsRange(
        ref PvsData data,
        GameTick fromTick,
        GameTick toTick,
        ref PvsBudget budget)
    {
        var enteredSinceLastSent = fromTick == GameTick.Zero
                                   || data.LastSeen == GameTick.Zero
                                   || data.LastSeen != toTick - 1;

        var entering = enteredSinceLastSent
                      || data.EntityLastAcked == GameTick.Zero
                      || data.EntityLastAcked < fromTick // this entity was not in the last acked state.
                      || data.LastLeftView >= fromTick; // entity left and re-entered sometime after the last acked tick

        // If the entity is entering, but we already sent this entering entity in the last message, we won't add it to
        // the budget. Chances are the packet will arrive in a nice and orderly fashion, and the client will stick to
        // their requested budget. However this can cause issues if a packet gets dropped, because a player may create
        // 2x or more times the normal entity creation budget.
        if (enteredSinceLastSent)
        {
            // Entities that entered in earlier states and aren't acked yet get resent regardless. Only hold back new
            // ones while too many are still unacked, which keeps state sizes bounded during a burst on high ping.
            // This is typically how games do it but also we're a lot laggier / heavier than a normal game (for nowTM).
            if (budget.Exhausted)
            {
                return (entering, true);
            }

            budget.EnterCount++;

            if (data.EntityLastAcked == GameTick.Zero)
                budget.NewCount++;
        }

        if (entering)
            budget.EnteringSent++;

        return (entering, false);
    }
}
