using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Microsoft.Extensions.ObjectPool;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Map;
using Robust.Shared.Network;
using Robust.Shared.Network.Messages;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

/// <summary>
/// Class for storing session specific PVS data.
/// </summary>
internal sealed class PvsSession(ICommonSession session, ResizableMemoryRegion<PvsData> memoryRegion, int sentHistorySize)
{
#if DEBUG
    public HashSet<NetEntity> ToSendSet = new();
#endif

    public readonly ICommonSession Session = session;

    public readonly ResizableMemoryRegion<PvsData> DataMemory = memoryRegion;

    public INetChannel Channel => Session.Channel;

    /// <summary>
    /// All entities that this session saw during the last <see cref="PvsSystem.SentHistorySize"/> ticks.
    /// </summary>
    public OverflowDictionary<GameTick, PvsHistory> PreviouslySent = new(sentHistorySize);

    /// <summary>
    /// <see cref="PreviouslySent"/> overflow in case a player's last ack is more than
    /// <see cref="PvsSystem.SentHistorySize"/> ticks behind the current tick.
    /// </summary>
    public (GameTick Tick, PvsHistory SentEnts)? Overflow;

    /// <summary>
    /// The client's current visibility mask.
    /// </summary>
    public int VisMask;
    public int ViewSlice = 1;
    public HashSet<int>? ExtraSlices;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool SeesSlice(int slice) => slice == 0 || slice == ViewSlice || ExtraSlices?.Contains(slice) == true;

    /// <summary>
    /// The list that is currently being prepared for sending.
    /// </summary>
    public PvsHistoryBuffer? ToSend;

    /// <summary>
    /// The <see cref="ToSend"/> list from the previous tick. Also caches the current tick that the PVS leave message
    /// should belong to, in case the processing is ever run asynchronously with normal system/game ticking.
    /// </summary>
    public (GameTick ToTick, PvsHistory PreviouslySent)? LastSent;

    /// <summary>
    /// Visible chunks, sorted by proximity to the client's viewers.
    /// </summary>
    public readonly List<(PvsChunk Chunk, float ChebyshevDistance)> Chunks = new();

    /// <summary>
    /// Unsorted set of visible chunks. Used to construct the <see cref="Chunks"/> list.
    /// </summary>
    public readonly HashSet<PvsChunk> ChunkSet = new();

    /// <summary>
    /// Squared distance ta all of the visible chunks.
    /// </summary>
    public readonly List<float> ChunkDistanceSq = new();

    /// <summary>
    /// The client's current eyes/viewers.
    /// </summary>
    public readonly List<(EntityUid Uid, MapCoordinates Position, float Scale)> Viewers = new(1);
    public PvsViewCache? ViewCache;

    /// <summary>
    /// If true, the client has explicitly requested a full state. Unlike the first state, we will send them all data,
    /// not just data that cannot be implicitly inferred from entity prototypes.
    /// </summary>
    public bool RequestedFull = false;

    /// <summary>
    /// The earliest time the client may request another full state.
    /// </summary>
    public TimeSpan FullStateRequestCooldownEnd;

    /// <summary>
    /// List of entity states to send to the client.
    /// </summary>
    public readonly List<EntityState> States = new();

    // Unculled updates and replays send chunk entities after their roots.
    public List<EntityState>? ChunkStates;

    /// <summary>
    /// Information about the current number of entities that are being sent to the player this tick. Used to enforce
    /// pvs budgets.
    /// </summary>
    public PvsBudget Budget;

    /// <summary>
    /// <see cref="PvsBudget.EnteringSent"/> from the last state sent to this player.
    /// </summary>
    public int LastEnteringSent;

    /// <summary>
    /// The tick of the last acknowledged game state.
    /// </summary>
    public GameTick LastReceivedAck;

    /// <summary>
    /// Start tick for the time window of data that has to be sent to this player.
    /// </summary>
    public GameTick FromTick;

    // Updated once per session by its serialization / send job respectively.
    public long SerializationCost;
    public int SmallPacketCooldown;

    // TODO PVS support this properly. I.e., add a command, and remove from _seenAllEnts
    public bool DisableCulling;

    /// <summary>
    /// List of entities that have left the player's view this tick.
    /// </summary>
    public readonly List<NetEntity> LeftView = new();

    /// <summary>
    /// List of chunk entities that have left the player's view this tick.
    /// </summary>
    public readonly List<NetEntity> LeftViewChunkEntities = new();

    public readonly List<SessionState> PlayerStates = new();

    /// <summary>
    /// Entities deleted since <see cref="FromTick"/> sent with the current game state.
    /// </summary>
    public readonly List<NetEntity> Deletions = new();

    /// <summary>
    /// Deleted entities that this session was sent, with the tick they were deleted on. Entries are removed once the
    /// session acks a later tick.
    /// </summary>
    public readonly Queue<(GameTick Tick, NetEntity Entity)> DeletionHistory = new();

    /// <summary>
    /// Whether this session was sent states with culling disabled since its PVS data was last cleared.
    /// </summary>
    /// <remarks>
    /// Those states don't record which entities were sent so every deletion has to be treated as one the session saw.
    /// </remarks>
    public bool SentUnculled;
    public uint LastMessage;
    public uint LastInput;

    /// <summary>
    /// The serialized game state object. Null if there is no state waiting to be sent.
    /// </summary>
    public MemoryStream? StateStream;

    /// <summary>
    /// <see cref="_stateBuffer"/> gets replaced once states fit in this many bytes again. This is to stop temporary large states inflating memory forever.
    /// </summary>
    internal const int MaxIdleStateBuffer = 256 * 1024;

    /// <summary>
    /// Backing stream for <see cref="StateStream"/>, reused for every state sent to this player.
    /// </summary>
    private MemoryStream _stateBuffer = new();

    // Reuse oversized startup buffers across successive join waves. Only the
    // session owns a rented stream until the previous send job has completed.
    private sealed class SnapshotPolicy : PooledObjectPolicy<MemoryStream>
    {
        public override MemoryStream Create() => new();

        public override bool Return(MemoryStream stream)
        {
            if (stream.Capacity <= MaxIdleStateBuffer || stream.Capacity > 2 * 1024 * 1024)
                return false;
            stream.SetLength(0);
            return true;
        }
    }

    private static readonly DefaultObjectPool<MemoryStream> Snapshots = new(new SnapshotPolicy(), 16);

    /// <summary>
    /// Get an empty stream to serialize the next state into. The previous state must have been sent already.
    /// </summary>
    public MemoryStream GetStateBuffer(int hint = 0)
    {
        if (_stateBuffer.Capacity > MaxIdleStateBuffer && _stateBuffer.Length <= MaxIdleStateBuffer)
        {
            Snapshots.Return(_stateBuffer);
            _stateBuffer = new MemoryStream();
        }

        if (_stateBuffer.Capacity == 0 && hint > 0)
        {
            if (hint > MaxIdleStateBuffer)
                _stateBuffer = Snapshots.Get();
            if (_stateBuffer.Capacity < hint)
                _stateBuffer.Capacity = hint;
        }

        _stateBuffer.SetLength(0);
        return _stateBuffer;
    }

    /// <summary>
    /// Whether we should force reliable sending of the <see cref="MsgState"/>.
    /// </summary>
    public bool ForceSendReliably { get; set; }

    /// <summary>
    /// Clears all stored game state data. This should only be used after the game state has been serialized.
    /// </summary>
    public void ClearState()
    {
        PlayerStates.Clear();
        Deletions.Clear();
        Chunks.Clear();
        ChunkSet.Clear();
        States.Clear();
    }
}

/// <summary>
/// Class for storing session-specific information about when an entity was last sent to a player.
/// </summary>
/// <remarks>
/// Indexed independently of the metadata free list. Keep the three ticks
/// tightly packed, as every session has a slot for every allocated index.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct PvsData
{
    /// <summary>
    /// Tick at which this entity was last sent to a player.
    /// </summary>
    public GameTick LastSeen;

    /// <summary>
    /// Tick at which an entity last left a player's PVS view.
    /// </summary>
    public GameTick LastLeftView;

    /// <summary>
    /// Stores the last tick at which a given entity was acked by a player. Used to avoid re-sending the whole entity
    /// state when an item re-enters PVS. This is only the same as the player's last acked tick if the entity was
    /// present in that state.
    /// </summary>
    public GameTick EntityLastAcked;
}

/// <summary>
/// Metadata and the free list share storage. Their element sizes must match.
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsMetadata
{
    /// <summary>
    /// Tick at which this entity was last sent to a player.
    /// </summary>
    public NetEntity NetEntity;

    public GameTick LastModifiedTick;

    // TODO PVS maybe store as int?
    // Theres extra space anyways, and the mask checks always need to convert to an int first, so it'd probably be faster too.
    public ushort VisMask;
    private byte _flags;

    /// <summary>
    /// Flag for whether this entity is a chunk entity and should we special-case its detachment.
    /// </summary>
    public bool IsChunkEntity
    {
        readonly get => (_flags & 0x80) != 0;
        set => _flags = value ? (byte) (_flags | 0x80) : (byte) (_flags & ~0x80);
    }

    public EntityLifeStage LifeStage
    {
        readonly get => (EntityLifeStage) (_flags & 0x7F);
        set => _flags = (byte) (((byte) value & 0x7F) | (_flags & 0x80));
    }

    // Zero means ordinary, unfiltered 2D content. Occupies the free-link word while assigned.
    public int Slice;

    [Conditional("DEBUG")]
    public readonly void Validate(MetaDataComponent comp)
    {
        DebugTools.AssertEqual(NetEntity, comp.NetEntity);
        DebugTools.AssertEqual(VisMask, comp.VisibilityMask);
        DebugTools.Assert(LifeStage == comp.EntityLifeStage);
        DebugTools.Assert(LastModifiedTick == comp.EntityLastModifiedTick || LastModifiedTick.Value == 0);
    }
}

[StructLayout(LayoutKind.Sequential, Size = 16)]
internal struct PvsMetadataFreeLink
{
#if DEBUG
    static unsafe PvsMetadataFreeLink()
    {
        DebugTools.Assert(sizeof(PvsMetadataFreeLink) == sizeof(PvsMetadata));
    }
#endif

    public int Pad0;
    public int Pad1;
    public int Pad2;
    // Overlaps PvsMetadata.Slice only after the slot is released.
    public PvsIndex NextFree;
}

/// <summary>
/// Struct for storing information about the current number of entities that are being sent to the player this tick.
/// Used to enforce pvs budgets.
/// </summary>
internal struct PvsBudget
{
    public int NewLimit;
    public int EnterLimit;
    public int DirtyCount;
    public int EnterCount;
    public int NewCount;

    /// <summary>
    /// Most entering entities the client can have unacknowledged at once. Entering entities are resent in every state
    /// until the client acks one containing them, so without this a burst of them grows states with the client's ping.
    /// </summary>
    public int UnackedEnterLimit;

    /// <summary>
    /// Entering entities sent in the previous state. Those that are still unacknowledged get resent this tick.
    /// </summary>
    public int UnackedEnterCarried;

    public readonly bool Exhausted => NewCount >= NewLimit || EnterCount >= EnterLimit ||
        UnackedEnterCarried + EnterCount >= UnackedEnterLimit;

    /// <summary>
    /// Entering entities sent so far this tick, including resends.
    /// </summary>
    public int EnteringSent;
}
