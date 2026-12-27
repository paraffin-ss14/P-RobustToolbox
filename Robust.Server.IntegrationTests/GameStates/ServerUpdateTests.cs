using System.Numerics;
using Microsoft.Extensions.ObjectPool;
using Moq;
using NUnit.Framework;
using Robust.Server.Configuration;
using Robust.Server.GameObjects;
using Robust.Server.GameStates;
using Robust.Server.Player;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.UnitTesting.Server;

namespace Robust.Server.IntegrationTests.GameStates;

[TestFixture]
internal sealed class ServerUpdateTests
{
    [Test]
    public void SessionTicksArePackedSeparatelyFromTheFreeList()
    {
        Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<PvsData>(), Is.EqualTo(12));
        Assert.That(System.Runtime.CompilerServices.Unsafe.SizeOf<PvsMetadata>(),
            Is.EqualTo(System.Runtime.CompilerServices.Unsafe.SizeOf<PvsMetadataFreeLink>()));
    }

    [Test]
    public void AppendingHistoryPreservesOldAcksUntilLastReferenceIsReturned()
    {
        var pool = new DefaultObjectPool<PvsHistoryBuffer>(new DefaultPooledObjectPolicy<PvsHistoryBuffer>());
        var buffer = pool.Get();
        for (var i = 0; i < 128; i++)
            buffer.Add(new PvsIndex(i));
        var first = new PvsHistory(buffer);
        var next = new PvsHistoryBuffer();
        next.AddRange(buffer);
        next.Add(new PvsIndex(128));
        Assert.That(first.TryExtend(next, out var second), Is.True);
        Assert.That(first.Indices.Length, Is.EqualTo(128));
        Assert.That(second.Indices.Length, Is.EqualTo(129));
        Assert.That(first.IsPrefixOf(second), Is.True);
        Assert.That(second.IsPrefixOf(first), Is.False);
        next[61] = new PvsIndex(512);
        Assert.That(second.TryExtend(next, out _), Is.False);
        Assert.That(first.Indices[61].Index, Is.EqualTo(61));
        second.Release(pool);
        Assert.That(first.Indices[127].Index, Is.EqualTo(127));
        first.Release(pool);
        var recycled = pool.Get();
        Assert.That(recycled, Is.SameAs(buffer));
        Assert.That(recycled, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void DenseHistoryTracksDeletionsAndReentry(bool asyncSend)
    {
        var timing = new GameTiming();
        var sim = RobustServerSimulation.NewSimulation().RegisterDependencies(di =>
        {
            di.RegisterInstance<IGameTiming>(timing, overwrite: true);
            di.RegisterInstance<IBaseServer>(new Mock<IBaseServer>().Object, overwrite: true);
            di.Register<IPlayerManager, PlayerManager>(overwrite: true);
            di.Register<ISharedPlayerManager, PlayerManager>(overwrite: true);
        }).InitializeInstance();
        var config = sim.Resolve<IConfigurationManager>();
        config.SetCVar(CVars.NetPVS, true);
        config.SetCVar(CVars.NetPvsAsync, asyncSend);
        config.SetCVar(ServerPerformanceCVars.CompactHistory, true);
        config.SetCVar(ServerPerformanceCVars.DenseChunks, true);
        config.SetCVar(ServerPerformanceCVars.BatchDeletions, true);
        var entities = sim.Resolve<IEntityManager>();
        var players = (PlayerManager)sim.Resolve<IPlayerManager>();
        var pvs = entities.System<PvsSystem>();
        var transform = entities.System<SharedTransformSystem>();
        var (map, _) = sim.CreateMap();
        var near = new EntityCoordinates(map, Vector2.One);
        var far = new EntityCoordinates(map, new Vector2(250, 250));
        var objects = Enumerable.Range(0, 640).Select(_ => entities.SpawnAttachedTo(null, near)).ToArray();
        var hidden = entities.SpawnAttachedTo(null, far);
        var observers = new ICommonSession[5];
        for (var i = 0; i < observers.Length; i++)
        {
            var session = (DummySession)players.AddDummySession(new NetUserId(Guid.NewGuid()), $"p{i}");
            session.Status = SessionStatus.InGame;
            session.AttachedEntity = entities.SpawnAttachedTo(null, i < 4 ? near : far);
            players.UpdateState(session);
            observers[i] = session;
        }

        void Send()
        {
            pvs.Update(1f / 30);
            pvs.SendGameStates(observers);
            pvs.ProcessDisconnections();
            timing.CurTick += 1;
        }

        for (var i = 0; i < 24; i++)
            Send();
        var data = pvs.PlayerData[observers[0]];
        var ptr = entities.GetComponent<MetaDataComponent>(objects[^1]).PvsData;
        Assert.That(data.DataMemory.GetRef(ptr.Index).LastSeen, Is.EqualTo(timing.CurTick - 1));
        Assert.That(data.DataMemory.GetRef(ptr.Index).EntityLastAcked, Is.EqualTo(timing.CurTick - 2));
        var previous = data.PreviouslySent[timing.CurTick - 2];
        Assert.That(previous.IsPrefixOf(data.PreviouslySent[timing.CurTick - 1]), Is.True);

        var expected = objects.Take(513).Select(uid => entities.GetNetEntity(uid)).ToArray();
        var hiddenId = entities.GetNetEntity(hidden);
        foreach (var obj in objects.Take(513))
            entities.DeleteEntity(obj);
        entities.DeleteEntity(hidden);
        config.SetCVar(ServerPerformanceCVars.BatchDeletions, false);
        Send();
        Assert.That(data.DeletionHistory.Select(x => x.Entity), Is.EqualTo(expected));
        Assert.That(pvs.PlayerData[observers[4]].DeletionHistory.Select(x => x.Entity), Is.EqualTo(new[] { hiddenId }));
        var left = timing.CurTick;
        transform.SetLocalPosition(objects[^1], far.Position);
        Send();
        Assert.That(data.DeletionHistory, Is.Empty);
        Assert.That(data.DataMemory.GetRef(ptr.Index).LastLeftView, Is.EqualTo(left));
        transform.SetLocalPosition(objects[^1], near.Position);
        Send();
        Assert.That(data.DataMemory.GetRef(ptr.Index).LastSeen, Is.EqualTo(timing.CurTick - 1));
        config.SetCVar(CVars.NetForceAckThreshold, 10);
        for (var i = 0; i < 40; i++)
            Send();
        Assert.That(data.DataMemory.GetRef(ptr.Index).EntityLastAcked, Is.EqualTo(timing.CurTick - 2));
        foreach (var observer in observers)
            players.SetStatus(observer, SessionStatus.Disconnected);
        pvs.ProcessDisconnections();
        Assert.That(pvs.PlayerData, Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SessionUpdatesRefreshEyesAndDrainDisconnects(bool asyncSend)
    {
        var timing = new GameTiming();
        var factory = RobustServerSimulation.NewSimulation();
        factory.RegisterDependencies(di =>
        {
            di.RegisterInstance<IGameTiming>(timing, overwrite: true);
            di.RegisterInstance<IBaseServer>(new Mock<IBaseServer>().Object, overwrite: true);
            di.Register<IPlayerManager, PlayerManager>(overwrite: true);
            di.Register<ISharedPlayerManager, PlayerManager>(overwrite: true);
        });
        factory.RegisterComponents(components => components.RegisterClass<ViewSubscriberComponent>());
        factory.RegisterEntitySystems(systems =>
        {
            systems.LoadExtraSystemType<ViewSubscriberSystem>();
            systems.LoadExtraSystemType<EyeSystem>();
            systems.LoadExtraSystemType<EyeComponent.EyeComponent_AutoNetworkSystem>();
        });
        var sim = factory.InitializeInstance();
        var config = sim.Resolve<IConfigurationManager>();
        config.SetCVar(CVars.NetPVS, true);
        config.SetCVar(CVars.NetPvsAsync, asyncSend);
        config.SetCVar(ServerPerformanceCVars.ViewCache, true);
        var entities = sim.Resolve<IEntityManager>();
        var pvs = entities.System<PvsSystem>();
        var eyes = entities.System<SharedEyeSystem>();
        var views = entities.System<ViewSubscriberSystem>();
        var players = (PlayerManager)sim.Resolve<IPlayerManager>();
        var (map, mapId) = sim.CreateMap();
        var body = entities.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(2, 1)));
        var camera = entities.SpawnAttachedTo(null, new EntityCoordinates(map, new Vector2(3, 2)));
        var eye = entities.AddComponent<EyeComponent>(camera);
        eyes.SetVisibilityMask(camera, 8, eye);
        eyes.SetOffset(camera, new Vector2(0, 4), eye);
        eyes.SetPvsScale((camera, eye), 2f);

        var player = (DummySession)players.AddDummySession(new NetUserId(Guid.NewGuid()), "observer");
        player.Status = SessionStatus.InGame;
        player.AttachedEntity = body;
        views.AddViewSubscriber(camera, player);
        views.AddViewSubscriber(body, player);
        players.UpdateState(player);
        var snapshot = new List<ICommonSession>();
        void Update()
        {
            players.CopyInGameSessions(snapshot);
            pvs.SendGameStates(snapshot.ToArray());
            timing.CurTick += 1;
        }

        Update();
        var data = pvs.PlayerData[player];
        Assert.That(data.Viewers, Has.Count.EqualTo(2));
        Assert.That(data.ViewCache, Is.Null);
        Assert.That(data.Viewers[0].Uid, Is.EqualTo(body));
        Assert.That(data.Viewers[1].Uid, Is.EqualTo(camera));
        Assert.That(data.Viewers[1].Position, Is.EqualTo(new MapCoordinates(new Vector2(3, 6), mapId)));
        Assert.That(data.Viewers[1].Scale, Is.EqualTo(2f));
        Assert.That(data.VisMask, Is.EqualTo(EyeComponent.DefaultVisibilityMask | 8));

        views.RemoveViewSubscriber(camera, player);
        views.RemoveViewSubscriber(body, player);
        Update();
        Assert.That(data.Viewers, Has.Count.EqualTo(1));
        Assert.That(data.ViewCache, Is.Not.Null);
        Assert.That(data.VisMask, Is.EqualTo(EyeComponent.DefaultVisibilityMask));
        config.SetCVar(ServerPerformanceCVars.ViewCache, false);
        Update();
        Assert.That(data.ViewCache, Is.Null);

        players.SetStatus(player, SessionStatus.Disconnected);
        Update();
        Assert.That(snapshot, Is.Empty);
        Assert.That(pvs.PlayerData, Is.Empty);

        // Reuse the dummy session. A stale disconnect on the following tick
        // would throw away the new session's history and replace it again.
        player.Status = SessionStatus.InGame;
        Update();
        var rejoined = pvs.PlayerData[player];
        Update();
        Assert.That(pvs.PlayerData[player], Is.SameAs(rejoined));
        players.SetStatus(player, SessionStatus.Disconnected);
        Update();
    }

    [TestCase(0.5f)]
    [TestCase(1f)]
    [TestCase(2.75f)]
    public void SlidingWindowMatchesOriginalEnumerator(float radius)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var (map, _) = sim.CreateMap();
        var (other, _) = sim.CreateMap();
        var cells = new Dictionary<PvsChunkLocation, PvsChunk>();
        var window = new PvsViewCache.Window();
        var range = radius * PvsSystem.ChunkSize;
        foreach (var root in new[] { map, other })
        for (var x = -6; x <= 6; x++)
        for (var y = -5; y <= 5; y++)
        {
            if ((x + y) % 3 != 0)
                cells.Add(new PvsChunkLocation(root, new Vector2i(x, y)), new PvsChunk());
        }

        void Check(EntityUid root, Vector2 position, long revision)
        {
            var expected = new List<PvsChunk>();
            var indices = new ChunkIndicesEnumerator(position, range, PvsSystem.ChunkSize);
            while (indices.MoveNext(out var index))
            {
                if (cells.TryGetValue(new PvsChunkLocation(root, index.Value), out var chunk))
                    expected.Add(chunk);
            }

            Assert.That(window.Refresh(root, position, range, revision, cells), Is.True);
            Assert.That(window.Present, Is.EqualTo(expected));
        }

        for (var i = -10; i <= 10; i++)
            Check(map, new Vector2(i * 0.5f, i * -0.25f) * PvsSystem.ChunkSize, 0);
        Check(map, Vector2.Zero, 0);
        Check(map, Vector2.Zero, 0);
        cells[new PvsChunkLocation(map, Vector2i.Zero)] = new PvsChunk();
        Check(map, Vector2.Zero, 1);
        Check(other, Vector2.Zero, 1);
        Assert.That(window.Refresh(map, Vector2.Zero, PvsSystem.ChunkSize * 16, 2, cells), Is.False);
    }

    [TestCase(1)]
    [TestCase(15)]
    [TestCase(16)]
    [TestCase(30)]
    public void TwoDimensionalCutRequiresRemovingTheLastBridge(int cut)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        sim.Resolve<IConfigurationManager>().SetCVar(CVars.GridSplitting, true);
        var maps = sim.Resolve<IEntityManager>().System<SharedMapSystem>();
        var (_, mapId) = sim.CreateMap();
        var grid = maps.CreateGridEntity(mapId);
        var tiles = new List<(Vector2i, Tile)>();
        for (var x = 0; x < 32; x++)
        for (var y = -8; y < 8; y++)
            tiles.Add((new Vector2i(x, y), new Tile(1)));
        maps.SetTiles(grid, tiles);
        maps.SetTiles(grid, Enumerable.Range(-8, 15).Select(y => (new Vector2i(cut, y), Tile.Empty)).ToList());
        Assert.That(maps.GetAllGrids(mapId).Count(), Is.EqualTo(1));
        maps.SetTile(grid, new Vector2i(cut, 7), Tile.Empty);
        var sizes = maps.GetAllGrids(mapId).Select(g => maps.GetAllTiles(g.Owner, g.Comp).Count()).ToArray();
        Assert.That(sizes, Is.EquivalentTo(new[] { cut * 16, (31 - cut) * 16 }));
    }

    [Test]
    public void GridEditsPreserveConnectedTilesAndSplitMultipleIslands()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        sim.Resolve<IConfigurationManager>().SetCVar(CVars.GridSplitting, true);
        var maps = sim.Resolve<IEntityManager>().System<SharedMapSystem>();
        var (_, mapId) = sim.CreateMap();
        var grid = maps.CreateGridEntity(mapId);
        var tile = new Tile(1);
        maps.SetTiles(grid, Enumerable.Range(0, 128).Select(x => (new Vector2i(x, 0), tile)).ToList());
        maps.SetTile(grid, new Vector2i(16, 1), tile);
        maps.SetTile(grid, new Vector2i(16, 1), Tile.Empty);
        Assert.That(maps.GetAllGrids(mapId).Count(), Is.EqualTo(1));

        // Remove an entire chunk as well as a tile within another one.
        var cuts = Enumerable.Range(16, 16).Select(x => (new Vector2i(x, 0), Tile.Empty)).ToList();
        cuts.Add((new Vector2i(90, 0), Tile.Empty));
        maps.SetTiles(grid, cuts);
        var sizes = maps.GetAllGrids(mapId).Select(g => maps.GetAllTiles(g.Owner, g.Comp).Count()).ToArray();
        Assert.That(sizes, Is.EquivalentTo(new[] { 16, 58, 37 }));
        Assert.That(maps.GetAllTiles(grid.Owner, grid.Comp).Count(), Is.EqualTo(58));
    }
}
