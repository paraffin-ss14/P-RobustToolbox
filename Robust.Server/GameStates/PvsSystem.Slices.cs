using System.Collections.Generic;
using Robust.Shared.GameObjects;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem
{
    private readonly Dictionary<EntityUid, int> _slices = new();

    // All writes run on the game thread, before the parallel visibility pass.
    // A child's visibility follows its parent unless it has an explicit slice.
    internal void SetDeck(EntityUid uid, int? deck)
    {
        if (deck is { } level)
        {
            var slice = level < 0 ? level : checked(level + 1);
            if (_slices.TryGetValue(uid, out var old) && old == slice)
                return;
            _slices[uid] = slice;
            RefreshSlice(uid, slice);
        }
        else if (_slices.Remove(uid) && _xformQuery.TryGetComponent(uid, out var xform))
        {
            RefreshSlice(uid, InheritedSlice(xform.ParentUid));
        }
    }

    private int InheritedSlice(EntityUid uid)
    {
        if (!_metaQuery.TryGetComponent(uid, out var meta) || meta.PvsData == PvsIndex.Invalid)
            return 0;
        return _metadataMemory.GetRef(meta.PvsData.Index).Slice;
    }

    private void RefreshSlice(EntityUid uid, int inherited)
    {
        if (!_metaQuery.TryGetComponent(uid, out var meta) || meta.PvsData == PvsIndex.Invalid)
            return;
        var slice = _slices.TryGetValue(uid, out var own) ? own : inherited;
        ref var entry = ref _metadataMemory.GetRef(meta.PvsData.Index);
        if (entry.Slice == slice)
            return;
        entry.Slice = slice;
        if (!_xformQuery.TryGetComponent(uid, out var transform))
            return;
        foreach (var child in transform._children)
            RefreshSlice(child, slice);
    }
}
