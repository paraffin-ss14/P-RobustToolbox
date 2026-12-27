using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.GameObjects;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

/// <summary>
/// Each tick owns a prefix of an append-only list. Never use the backing list's
/// current length for an ack: later ticks may have appended newly visible entities.
/// Only one worker at a time can modify a given session's history.
/// </summary>
internal readonly struct PvsHistory
{
    private readonly PvsHistoryBuffer _buffer;
    private readonly int _count;

    public ReadOnlySpan<PvsIndex> Indices => CollectionsMarshal.AsSpan(_buffer)[.._count];

    public PvsHistory(PvsHistoryBuffer buffer)
    {
        _buffer = buffer;
        _count = buffer.Count;
        buffer.References++;
    }

    public bool IsPrefixOf(PvsHistory next) => _buffer == next._buffer && _count <= next._count;

    public bool MatchesPrefix(PvsHistoryBuffer next)
    {
        return _count <= next.Count &&
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(next)[.._count]).SequenceEqual(MemoryMarshal.AsBytes(Indices));
    }

    public bool TryExtend(PvsHistoryBuffer next, out PvsHistory history)
    {
        if (_count < 64 || _count != _buffer.Count || !MatchesPrefix(next))
        {
            history = default;
            return false;
        }

        _buffer.AddRange(CollectionsMarshal.AsSpan(next)[_count..]);
        history = new PvsHistory(_buffer);
        return true;
    }

    public void Release(ObjectPool<PvsHistoryBuffer> pool)
    {
        DebugTools.Assert(_buffer.References > 0);
        if (--_buffer.References == 0)
            pool.Return(_buffer);
    }
}

internal sealed class PvsHistoryBuffer : List<PvsIndex>, IResettable
{
    public int References;

    public bool TryReset()
    {
        DebugTools.Assert(References == 0);
        Clear();
        return true;
    }
}
