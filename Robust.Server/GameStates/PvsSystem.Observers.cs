using System;
using System.Collections.Generic;
using System.Threading;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Network;
using Robust.Shared.Player;

namespace Robust.Server.GameStates;

// Local benchmark observers never enter PlayerManager, the player list, or the network.
// Their state uses the normal PVS budget, history, serializer and compression context.
public sealed partial class ServerGameStateManager
{
    public void BeginObservers(IReadOnlyList<EntityUid> eyes)
    {
#if FULL_RELEASE
        throw new NotSupportedException("Use a development server.");
#else
        if (Environment.GetEnvironmentVariable("P_DECK_LAB") != "1" || eyes.Count is < 1 or > 300 ||
            _pvs.Observers.Count != 0)
            throw new InvalidOperationException("Set P_DECK_LAB=1 on an isolated development server.");
        _pvs.ObserverBytes = _pvs.ObserverStates = 0;
        foreach (var eye in eyes)
        {
            var id = new NetUserId(Guid.NewGuid());
            const string name = "PVS observer";
            _pvs.Observers.Add(new DummySession(id, name, new SessionData(id, name))
            {
                AttachedEntity = eye,
                Status = SessionStatus.InGame
            });
        }
#endif
    }

    public (long States, long Bytes) EndObservers() => _pvs.StopObservers();
}

internal sealed partial class PvsSystem
{
    internal readonly List<ICommonSession> Observers = new();
    internal long ObserverBytes;
    internal long ObserverStates;

    internal (long, long) StopObservers()
    {
        WaitSendTask();
        WaitLeaveTask();
        _disconnected.AddRange(Observers);
        Observers.Clear();
        return (Interlocked.Read(ref ObserverStates), Interlocked.Read(ref ObserverBytes));
    }
}
