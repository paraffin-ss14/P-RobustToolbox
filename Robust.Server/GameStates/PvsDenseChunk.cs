using System;
using System.Runtime.InteropServices;
using Robust.Shared.GameObjects;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

/// <summary>
/// Read-only during serialization. A batch that is visible to an entire group
/// of players only needs one scan of its metadata per tick.
/// </summary>
internal sealed class PvsDenseChunk
{
    public const int BlockSize = 64;
    public PvsIndex[] Indices = [];
    public (int Mask, GameTick Modified)[] Blocks = [];

    public void Prepare(PvsChunk chunk, ReadOnlySpan<PvsMetadata> metadata)
    {
        var contents = CollectionsMarshal.AsSpan(chunk.Contents);
        var count = contents.Length / BlockSize;
        if (Blocks.Length < count)
        {
            var capacity = Math.Max(count, Blocks.Length * 2);
            Blocks = new (int, GameTick)[capacity];
            Indices = new PvsIndex[capacity * BlockSize];
        }

        for (var block = 0; block < count; block++)
        {
            var mask = 0;
            var modified = GameTick.Zero;
            var end = (block + 1) * BlockSize;
            for (var i = end - BlockSize; i < end; i++)
            {
                ref var ent = ref contents[i];
                var index = ent.Ptr;
                Indices[i] = index;
                ref readonly var meta = ref metadata[index.Index];
                meta.Validate(ent.Meta);
                mask |= meta.VisMask;
                // A vertical slice is specific to the viewer. Keep the per-entity check.
                if (meta.Slice != 0 || meta.LifeStage >= EntityLifeStage.Terminating)
                    modified = GameTick.MaxValue;
                else if (meta.LastModifiedTick > modified)
                    modified = meta.LastModifiedTick;
            }
            Blocks[block] = (mask, modified);
        }
    }
}
