using System;
using System.Collections.Generic;
using System.Diagnostics;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Extensions.ObjectPool;
using Prometheus;
using Robust.Server.Configuration;
using Robust.Server.DataMetrics;
using Robust.Server.GameObjects;
using Robust.Server.Player;
using Robust.Server.Replays;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Threading;
using Robust.Shared.Timing;
using Robust.Shared.Utility;
using Dependency = Robust.Shared.IoC.DependencyAttribute;

namespace Robust.Server.GameStates;

internal sealed partial class PvsSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _configManager = default!;
    [Dependency] private IServerEntityNetworkManager _netEntMan = default!;
    [Dependency] private IPlayerManager _playerManager = default!;
    [Dependency] private IParallelManager _parallelManager = default!;
    [Dependency] private IServerGameStateManager _serverGameStateManager = default!;
    [Dependency] private IServerNetConfigurationManager _netConfigManager = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private InputSystem _input = default!;
    [Dependency] private IServerNetManager _netMan = default!;
    [Dependency] private IParallelManagerInternal _parallelMgr = default!;
    [Dependency] private PvsOverrideSystem _pvsOverride = default!;
    [Dependency] private IServerReplayRecordingManager _replay = default!;
    [Dependency] private SharedMapSystem _maps = default!;

    // TODO make this a cvar. Make it in terms of seconds and tie it to tick rate?
    // Main issue is that I CBF figuring out the logic for handling it changing mid-game.
    public const int DirtyBufferSize = 20;

    /// <summary>
    /// How many ticks of sent entities to remember for each session.
    /// </summary>
    /// <remarks>
    /// If a client acks a tick that isn't in the history the server can't tell what they received and resends every
    /// visible entity each tick. Acks older than <see cref="ForceAckThreshold"/> are ignored so this covers any ack
    /// that can still be accepted.
    /// </remarks>
    public int SentHistorySize => Math.Max(ForceAckThreshold, DirtyBufferSize) + 1;

    private static readonly TimeSpan FullStateRequestCooldown = TimeSpan.FromSeconds(1);

    /// <summary>
    /// See <see cref="CVars.NetForceAckThreshold"/>.
    /// </summary>
    public int ForceAckThreshold { get; private set; }

    /// <summary>
    /// Is view culling enabled, or will we send the whole map?
    /// </summary>
    public bool CullingEnabled { get; private set; }

    /// <summary>
    /// <see cref="CVars.NetPvsUnackedEnterBudget"/>.
    /// </summary>
    private int _unackedEnterBudget;

    /// <summary>
    /// Size of the side of the view bounds square. Related to <see cref="CVars.NetMaxUpdateRange"/>
    /// </summary>
    private float _viewSize;

    /// <summary>
    /// Size of the side of the priority view bounds square. Related to <see cref="CVars.NetPvsPriorityRange"/>
    /// </summary>
    private float _priorityViewSize;

    /// <summary>
    /// Per-tick ack data to avoid re-allocating.
    /// </summary>
    private readonly List<PvsSession> _toAck = new();
    internal readonly HashSet<ICommonSession> PendingAcks = new();

    private PvsAckJob _ackJob;
    private PvsChunkJob _chunkJob;
    private PvsLeaveJob _leaveJob;
    private PvsDeletionsJob _deletionJob;
    private PvsSendJob _sendJob;
    private GameTick _sendTick;

    private EntityQuery<EyeComponent> _eyeQuery;
    private EntityQuery<MetaDataComponent> _metaQuery;
    private EntityQuery<TransformComponent> _xformQuery;

    private uint _oldestAck;
    private GameTick _lastOldestAck = GameTick.Zero;

    /// <summary>
    /// List of recently deleted entities.
    /// </summary>
    private readonly Queue<(GameTick Tick, NetEntity Entity)> _deletions = new();

    private readonly HashSet<EntityUid> _toDelete = new();

    /// <summary>
    /// The sessions that are currently being processed. Note that this is in general used by parallel & async tasks.
    /// Hence player disconnection processing is deferred and only run via <see cref="ProcessDisconnections"/>.
    /// </summary>
    private PvsSession[] _sessions = default!;

    private readonly InitialStateQueue<ICommonSession> _initialStates = new();
    private int _initialStatesPerTick;
    private static readonly Gauge JoinBacklog = Metrics.CreateGauge(
        "robust_server_initial_states_waiting", "In-game sessions awaiting their first state.");

    private bool _compactHistory;
    private bool _denseChunks;
    private bool _async;
    private volatile bool _measurePayloads;

    private DefaultObjectPool<PvsThreadResources> _threadResourcesPool = default!;
    private EntityEventBus.DirectedEventHandler?[]? _getStateHandlers;

    private static readonly Histogram Histogram = Metrics.CreateHistogram("robust_game_state_update_usage",
        "Amount of time spent processing different parts of the game state update", new HistogramConfiguration
        {
            LabelNames = new[] {"area"},
            Buckets = Histogram.ExponentialBuckets(0.000_001, 1.5, 25)
        });

    private static readonly Histogram.Child AckTime = Histogram.WithLabels("Process Acks");
    private static readonly Histogram.Child ChunksTime = Histogram.WithLabels("Get Chunks");
    private static readonly Histogram.Child UpdateChunksTime = Histogram.WithLabels("Update Chunks & Overrides");
    private static readonly Histogram.Child DirtyTime = Histogram.WithLabels("Clean Dirty");
    private static readonly Histogram.Child LeaveTime = Histogram.WithLabels("Process Leave");
    private static readonly Histogram.Child SendTime = Histogram.WithLabels("Send States");
    private static readonly Histogram.Child SerializeTime = Histogram.WithLabels("Serialize States");
    private static readonly Histogram.Child CullTime = Histogram.WithLabels("Cull History");
    private static readonly Histogram.Child WaitTime = Histogram.WithLabels("Wait Previous Jobs");
    private static readonly Counter StateBytes = Metrics.CreateCounter(
        "robust_server_game_state_uncompressed_bytes_total", "Serialized game state bytes before compression.");
    private static readonly Counter PayloadBytes = Metrics.CreateCounter(
        "robust_server_game_state_encoded_bytes_total", "Encoded game state bytes including length fields, excluding transport headers.");

    public override void Initialize()
    {
        base.Initialize();

        if (Marshal.SizeOf<PvsMetadata>() != Marshal.SizeOf<PvsMetadataFreeLink>())
            throw new InvalidOperationException("PVS metadata and free list sizes must match.");

        _deletionJob = new PvsDeletionsJob(this);
        _sendJob = new PvsSendJob(this);
        _leaveJob = new PvsLeaveJob(this);
        _chunkJob = new PvsChunkJob(this);
        _ackJob = new PvsAckJob(this);

        _eyeQuery = GetEntityQuery<EyeComponent>();
        _metaQuery = GetEntityQuery<MetaDataComponent>();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<MapRemovedEvent>(OnMapChanged);
        SubscribeLocalEvent<GridRemovalEvent>(OnGridRemoved);
        SubscribeLocalEvent<TransformComponent, TransformStartupEvent>(OnTransformStartup);
        SubscribeLocalEvent<ChunkEntityAddedEvent>(OnChunkEntityAdded);
        SubscribeLocalEvent<ChunkEntityRemovedEvent>(OnChunkEntityRemoved);
        _playerManager.PlayerStatusChanged += OnPlayerStatusChanged;
        _transform.OnBeforeMoveEvent += OnEntityMove;
        EntityManager.EntityAdded += OnEntityAdded;
        EntityManager.EntityDeleted += OnEntityDeleted;
        EntityManager.AfterEntityFlush += AfterEntityFlush;
        EntityManager.BeforeEntityTerminating += OnEntityTerminating;

        Subs.CVar(_configManager, ServerPerformanceCVars.InitialStatesPerTick,
            v => _initialStatesPerTick = Math.Max(0, v), true);
        Subs.CVar(_configManager, CVars.NetPVS, SetPvs, true);
        Subs.CVar(_configManager, CVars.NetMaxUpdateRange, OnViewsizeChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsPriorityRange, OnPriorityRangeChanged, true);
        Subs.CVar(_configManager, CVars.NetForceAckThreshold, OnForceAckChanged, true);
        Subs.CVar(_configManager, CVars.NetPvsUnackedEnterBudget, v => _unackedEnterBudget = v, true);
        Subs.CVar(_configManager, CVars.NetPvsAsync, OnAsyncChanged, true);
        Subs.CVar(_configManager, CVars.MetricsEnabled, enabled => _measurePayloads = enabled, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.TransformCache, v => _transformCacheEnabled = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.CompactHistory, v => _compactHistory = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.DenseChunks, v => _denseChunks = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.BatchDeletions, v => _batchDeletions = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.ViewCache, v => _viewCacheEnabled = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.ScheduleHeavyFirst, v => _heavyFirst = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.ParallelThreshold, v => _parallelThreshold = Math.Max(2, v), true);
        Subs.CVar(_configManager, ServerPerformanceCVars.AdaptiveCompression, v => _adaptiveCompression = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.ProfileAllocations, v => _profileComponents = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.ExtendedMetrics, v => _extendedMetrics = v, true);
        Subs.CVar(_configManager, ServerPerformanceCVars.WorkerMetrics, v => _workerMetrics = v, true);
        Subs.CVar(_configManager, CVars.NetPvsCompressLevel, ResetParallelism, true);

        _serverGameStateManager.ClientAck += OnClientAck;
        _serverGameStateManager.ClientRequestFull += OnClientRequestFull;
        _parallelMgr.ParallelCountChanged += ResetParallelism;

        InitializeDirty();
        InitializePvsArray();
    }

    public override void Shutdown()
    {
        base.Shutdown();

        _playerManager.PlayerStatusChanged -= OnPlayerStatusChanged;
        _transform.OnBeforeMoveEvent -= OnEntityMove;
        EntityManager.EntityAdded -= OnEntityAdded;
        EntityManager.EntityDeleted -= OnEntityDeleted;
        EntityManager.AfterEntityFlush -= AfterEntityFlush;
        EntityManager.BeforeEntityTerminating -= OnEntityTerminating;

        _parallelMgr.ParallelCountChanged -= ResetParallelism;

        _serverGameStateManager.ClientAck -= OnClientAck;
        _serverGameStateManager.ClientRequestFull -= OnClientRequestFull;

        _initialStates.Clear();
        JoinBacklog.Set(0);
        ClearPvsData();
        ShutdownDirty();
        _getStateHandlers = null;
    }

    public override void Update(float frameTime)
    {
        ProcessDeletions();
    }

    /// <summary>
    /// Send this tick's game state data to players.
    /// </summary>
    internal void SendGameStates(ReadOnlySpan<ICommonSession> players)
    {
        _getStateHandlers ??= EntityManager.EventBusInternal.GetNetCompEventHandlers<ComponentGetState>();

        // Wait for pending jobs and process disconnected players
        ProcessDisconnections();

        // Ensure each session has a PvsSession entry before starting any parallel jobs.
        if (!ReuseActiveSessions(players))
        {
            var selected = _initialStates.Select(players, PlayerData, _initialStatesPerTick);
            JoinBacklog.Set(_initialStates.Count);
            CacheSessionData(selected);
        }

        // Get visible chunks, and update any dirty chunks.
        BeforeSerializeStates();

        // Construct & serialize the game state for each player (and update the replay).
        SerializeStates();

        foreach (var uid in _toDelete)
        {
            QueueDel(uid);
        }
        _toDelete.Clear();

        // Compress & send the states.
        SendStates();

        // Cull deletion history.
        AfterSerializeStates();

        ProcessLeavePvs();
    }

    private void ResetParallelism(int _) => ResetParallelism();
    private void ResetParallelism()
    {
        var compressLevel = _configManager.GetCVar(CVars.NetPvsCompressLevel);
        // The * 2 is because trusting .NET won't take more is what got this code into this mess in the first place.
        _threadResourcesPool = new DefaultObjectPool<PvsThreadResources>(new PvsThreadResourcesObjectPolicy(compressLevel), _parallelMgr.ParallelProcessCount * 2);
    }

    private void OnAsyncChanged(bool value)
    {
        _async = value;
    }

    private void OnClientRequestFull(ICommonSession session, GameTick tick, NetEntity? missingEntity)
    {
        if (!PlayerData.TryGetValue(session, out var pvsSession))
            return;

        // A full state rebuild is expensive and the request is sent reliably.
        // Coalesce requests while one is pending and rate limit subsequent ones.
        var realTime = _gameTiming.RealTime;
        if (pvsSession.RequestedFull || pvsSession.FullStateRequestCooldownEnd > realTime)
            return;

        pvsSession.FullStateRequestCooldownEnd = realTime + FullStateRequestCooldown;

        var lastAcked = pvsSession.LastReceivedAck;

        var sb = new StringBuilder();
        sb.Append($"Client {session} requested full state on tick {tick}. Last Acked: {lastAcked}. Curtick: {_gameTiming.CurTick}.");

        if (missingEntity != null)
        {
            if (TryGetEntityData(missingEntity.Value, out var uid, out _))
            {
                sb.Append($" Apparently they received an entity without metadata: {ToPrettyString(uid)}.");
            }
            else
            {
                sb.Append($" Apparently they received an entity without metadata (No entity found).");
            }

            //sb.Append($" Entity last seen: {meta.PvsData[sessionData.Index].EntityLastAcked}");
        }

        Log.Warning(sb.ToString());
        ForceFullState(pvsSession);
    }

    private void ForceFullState(PvsSession session)
    {
        WaitSendTask();
        WaitLeaveTask();
        WaitDeletionTask();
        FlushSessionDeletions();
        session.LastReceivedAck = _gameTiming.CurTick;
        session.RequestedFull = true;
        ClearSendHistory(session);
        ClearPlayerPvsData(session);
    }

    private void OnViewsizeChanged(float value)
    {
        _viewSize = Math.Max(ChunkSize, value);
        OnPriorityRangeChanged(_configManager.GetCVar(CVars.NetPvsPriorityRange));
    }

    private void OnPriorityRangeChanged(float value)
    {
        _priorityViewSize = Math.Max(_viewSize, value);
    }

    private void OnForceAckChanged(int value)
    {
        ForceAckThreshold = value;

        WaitSendTask();
        WaitLeaveTask();

        foreach (var session in PlayerData.Values)
        {
            ResizeSendHistory(session);
        }
    }

    private void SetPvs(bool value)
    {
        _seenAllEnts.Clear();
        CullingEnabled = value;
    }

    private void CullDeletionHistory(GameTick oldestAck)
    {
        using var _ = new ServerTimer(CullTime);
        CullDeletionHistoryUntil(oldestAck);
        _maps.CullDeletionHistory(oldestAck);
    }

    private void GetEntityStates(PvsSession session)
    {
        // First, we send the client's own viewers. we want to ALWAYS send these, regardless of any pvs budget.
        AddForcedEntities(session);

        // After processing the entity's viewers, we set actual, budget limits.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session.Channel is { } channel and not DummyChannel)
        {
            (session.Budget.NewLimit, session.Budget.EnterLimit) = _netConfigManager.GetClientCVars(
                channel, CVars.NetPVSEntityBudget, CVars.NetPVSEntityEnterBudget);
        }
        else
        {
            session.Budget.NewLimit = CVars.NetPVSEntityBudget.DefaultValue;
            session.Budget.EnterLimit = CVars.NetPVSEntityEnterBudget.DefaultValue;
        }

        session.Budget.UnackedEnterLimit = _unackedEnterBudget;

        // Process all PVS overrides.
        AddAllOverrides(session);

        // Process all entities in visible PVS chunks
        AddPvsChunks(session);

#if DEBUG
        VerifySessionData(session);
#endif

        // A full state is sent reliably and counts as acked on send so ignore those.
        session.LastEnteringSent = session.RequestedFull ? 0 : session.Budget.EnteringSent;

        var toSend = session.ToSend!;
        PvsHistory history;
        if (_compactHistory && session.LastSent is { } last &&
            last.PreviouslySent.TryExtend(toSend, out history))
        {
            _entDataListPool.Return(toSend);
        }
        else
        {
            history = new PvsHistory(toSend);
        }
        session.ToSend = null;

        // Add the constructed list of visible entities to this client's history.
        if (!session.PreviouslySent.Add(_gameTiming.CurTick, history, out var oldEntry))
            return;

        var fromTick = session.FromTick;
        if (oldEntry.Value.Key <= fromTick || session.Overflow != null)
        {
            oldEntry.Value.Value.Release(_entDataListPool);
            return;
        }

        // The clients last ack is too late, the overflow dictionary size has been exceeded, and we will no
        // longer have information about the sent entities. This means we would no longer be able to add
        // entities to _ackedEnts.
        //
        // If the client has enough latency, this result in a situation where we must constantly assume that every entity
        // that needs to get sent to the client is being received by them for the first time.
        //
        // In order to avoid this, while also keeping the overflow dictionary limited in size, we keep a single
        // overflow state, so we can at least periodically update the acked entities.

        // This is pretty shit and there is probably a better way of doing this.
        session.Overflow = oldEntry.Value;
    }

#if DEBUG
    private void VerifySessionData(PvsSession pvsSession)
    {
        var toSend = pvsSession.ToSend!;
        var toSendSet = pvsSession.ToSendSet;
        toSendSet.Clear();

        foreach (var intPtr in toSend)
        {
            toSendSet.Add(IndexToNetEntity(intPtr));
        }
        DebugTools.AssertEqual(toSend.Count, toSendSet.Count);

        foreach (var intPtr in CollectionsMarshal.AsSpan(toSend))
        {
            ref var data = ref pvsSession.DataMemory.GetRef(intPtr.Index);
            DebugTools.AssertEqual(data.LastSeen, _gameTiming.CurTick);
        }

        pvsSession.PreviouslySent.TryGetValue(_gameTiming.CurTick - 1, out var lastSent);
        foreach (var intPtr in lastSent.Indices)
        {
            ref var data = ref pvsSession.DataMemory.GetRef(intPtr.Index);
            DebugTools.Assert(data.LastSeen != GameTick.Zero);
            DebugTools.AssertEqual(toSendSet.Contains(IndexToNetEntity(intPtr)), data.LastSeen == _gameTiming.CurTick);
            DebugTools.Assert(data.LastSeen == _gameTiming.CurTick
                              || data.LastSeen == _gameTiming.CurTick - 1);
        }
    }
#endif

    private void CullDeletionHistoryUntil(GameTick tick)
    {
        if (tick == GameTick.MaxValue)
        {
            _deletions.Clear();
            return;
        }

        // Deletions are appended on the game thread in tick order.
        while (_deletions.TryPeek(out var entry) && entry.Tick <= tick)
            _deletions.Dequeue();
    }

    private void BeforeSerializeStates()
    {
        DebugTools.Assert(_chunks.Values.All(x => Exists(x.Map) && Exists(x.Root)));
        DebugTools.Assert(_chunkSets.Keys.All(Exists));

        var ackJob = ProcessQueuedAcks();

        // Figure out what chunks players can see and cache some chunk data.
        if (CullingEnabled)
        {
            GetVisibleChunks();
            ProcessVisibleChunks();
        }

        if (ackJob == null)
            return;
        var start = _extendedMetrics ? Stopwatch.GetTimestamp() : 0;
        ackJob.WaitOne();
        if (start != 0)
            AckWaitTime.Observe(Stopwatch.GetElapsedTime(start).TotalSeconds);
    }

    internal void ProcessDisconnections()
    {
        if (_sendTask != null || _leaveTask != null || _deletionTask != null)
        {
            using var timer = new ServerTimer(WaitTime);
            WaitSendTask();
            WaitLeaveTask();
            // The deletion job enumerates PlayerData and writes session memory. Finish
            // it before removing sessions or adding new ones in CacheSessionData.
            WaitDeletionTask();
        }
        FlushSessionDeletions();
        _toAck.Clear();

        foreach (var session in _disconnected)
        {
            PendingAcks.Remove(session);
            _seenAllEnts.Remove(session);
            if (PlayerData.Remove(session, out var pvsSession))
            {
                ClearSendHistory(pvsSession);
                FreeSessionDataMemory(pvsSession);
                // A session object can re-enter after a disconnection.
                _snapshotInvalid = true;
            }
        }
        _disconnected.Clear();
    }

    private WaitHandle? _sendTask;

    private void WaitSendTask()
    {
        _sendTask?.WaitOne();
        _sendTask = null;
    }

    private void WaitLeaveTask()
    {
        _leaveTask?.WaitOne();
        _leaveTask = null;
    }

    private void WaitDeletionTask()
    {
        _deletionTask?.WaitOne();
        _deletionTask = null;
    }

    private bool _snapshotInvalid;

    private bool ReuseActiveSessions(ReadOnlySpan<ICommonSession> players)
    {
        if (_snapshotInvalid || _initialStates.Count != 0 || _sessions == null || _sessions.Length != players.Length)
            return false;
        // A stable snapshot requires neither dictionary lookups nor queue maintenance.
        for (var i = 0; i < players.Length; i++)
            if (!ReferenceEquals(_sessions[i].Session, players[i]))
                return false;
        return true;
    }

    internal void CacheSessionData(ReadOnlySpan<ICommonSession> players)
    {
        _snapshotInvalid = false;
        Array.Resize(ref _sessions, players.Length);
        for (var i = 0; i < players.Length; i++)
        {
            _sessions[i] = GetOrNewPvsSession(players[i]);
        }
    }

    private void AfterSerializeStates()
    {
        CleanupDirty();

        if (_oldestAck == GameTick.MaxValue.Value)
        {
            // There were no connected players?
            // In that case we just clear all deletion history.
            CullDeletionHistory(GameTick.MaxValue);
            _lastOldestAck = GameTick.Zero;
            return;
        }

        if (_oldestAck == _lastOldestAck.Value)
            return;

        _lastOldestAck = new(_oldestAck);
        CullDeletionHistory(_lastOldestAck);
    }
}

[ByRefEvent]
public struct ExpandPvsEvent(ICommonSession session, int mask)
{
    public readonly ICommonSession Session = session;

    /// <summary>
    /// List of entities that will get added to this session's PVS set. This will still respect visibility masks.
    /// </summary>
    public List<EntityUid>? Entities;

    /// <summary>
    /// List of entities that will get added to this session's PVS set. Unlike <see cref="Entities"/> this will also
    /// recursively add all children of the given entity. This will still respect visibility masks.
    /// </summary>
    public List<EntityUid>? RecursiveEntities;

    /// <summary>
    /// Visibility mask to use when adding entities. Defaults to the usual visibility mask for that client.
    /// </summary>
    /// <remarks>
    /// Note that this mask will affect all global & session overrides from <see cref="PvsOverrideSystem"/> for this
    /// client, not just the entities in <see cref="Entities"/> and <see cref="RecursiveEntities"/>.
    /// </remarks>
    public int VisMask = mask;
}
