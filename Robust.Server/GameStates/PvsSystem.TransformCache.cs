using System;
using System.Threading;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private bool _transformCacheEnabled;
    private bool _cacheTransforms;
    private const int CacheSize = 4096;
    private sealed record TransformEntry(GameTick FromTick, EntityState State);
    private TransformEntry?[]? _transforms;

    // Only the built-in transform handler is independent of the recipient. Never
    // share an entity if another component changed, even if filtered for this user.
    // A collision or a different ack tick falls back to the normal path.
    private EntityState? GetSharedTransform(EntityUid uid, GameTick fromTick, MetaDataComponent meta,
        ref ComponentGetState request)
    {
        // Different latency groups may need different deltas from the same
        // entity. Distribute them over the bounded table instead of letting
        // the first acknowledgement monopolize the entity's slot.
        var index = (meta.PvsData.Index ^ unchecked((int)fromTick.Value * 1543)) & (CacheSize - 1);
        ref var slot = ref _transforms![index];
        var existing = Volatile.Read(ref slot);
        if (existing != null)
            return existing.FromTick == fromTick && existing.State.NetEntity == meta.NetEntity
                ? existing.State : null;

        TransformComponent? transform = null;
        ushort id = 0;
        foreach (var (netId, component) in meta.NetComponents)
        {
            if (component.Deleted || !component.Initialized)
                return null;
            if (component.LastModifiedTick <= fromTick)
                continue;
            if (component is not TransformComponent xform || component.SessionSpecific ||
                component.SendOnlyToOwner || fromTick <= component.CreationTick)
                return null;
            transform = xform;
            id = netId;
        }

        if (transform == null)
            return null;

        var state = ComponentState(uid, transform, id, ref request, out _);
        // Use an array so ClearSessionState cannot return a shared list to a pool.
        var changes = new[] { new ComponentChange(id, state, transform.LastModifiedTick) };
        var result = new EntityState(meta.NetEntity, changes, meta.EntityLastModifiedTick);
        Interlocked.CompareExchange(ref slot, new TransformEntry(fromTick, result), null);
        return result;
    }
}
