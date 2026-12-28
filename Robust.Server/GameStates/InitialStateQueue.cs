using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Robust.Server.GameStates;

// Runs on the main thread after all jobs from the previous tick have joined.
// Queued clients have no history yet. Their first update is built from live state.
internal sealed class InitialStateQueue<T> where T : class
{
    private readonly Queue<T> _order = new();
    private readonly HashSet<T> _waiting = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<T> _live = new(ReferenceEqualityComparer.Instance);
    private readonly List<T> _selected = new();
    internal int Count => _order.Count;

    internal void Clear()
    {
        _order.Clear();
        _waiting.Clear();
        _live.Clear();
        _selected.Clear();
    }

    internal ReadOnlySpan<T> Select<TState>(ReadOnlySpan<T> players, Dictionary<T,TState> active, int limit)
    {
        _selected.Clear();
        if (limit <= 0 || players.Length <= limit)
        {
            if (_order.Count != 0)
                Clear();
            return players;
        }

        // With no backlog, avoid filling scratch collections for ordinary ticks.
        if (_order.Count == 0)
        {
            var joins = 0;
            foreach (var player in players)
                if (!active.ContainsKey(player) && ++joins > limit)
                    break;
            if (joins <= limit)
                return players;
        }

        foreach (var player in players)
        {
            if (active.ContainsKey(player))
                _selected.Add(player);
            else
            {
                _live.Add(player);
                if (_waiting.Add(player))
                    _order.Enqueue(player);
            }
        }

        // Reconcile against this tick's snapshot, including disconnects and
        // sessions that left InGame. Snapshot order cannot starve older joins.
        for (var i = _order.Count; i > 0; i--)
        {
            var player = _order.Dequeue();
            if (_live.Contains(player))
            {
                if (limit == 0)
                {
                    _order.Enqueue(player);
                    continue;
                }
                limit--;
                _selected.Add(player);
            }
            _waiting.Remove(player);
        }
        _live.Clear();
        return CollectionsMarshal.AsSpan(_selected);
    }
}
