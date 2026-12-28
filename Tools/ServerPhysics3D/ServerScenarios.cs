using System.Numerics;
using Moq;
using Robust.Server;
using Robust.Server.GameStates;
using Robust.Server.Player;
using Robust.Server.Physics3D;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.Enums;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Serialization.Manager;
using Robust.UnitTesting.Server;

internal static class ServerScenarios
{
    internal static void Run(Action<bool,string> check)
    {
        var clock = new GameTiming { TickRate = 30 };
        var sim = RobustServerSimulation.NewSimulation().RegisterDependencies(di =>
        {
            di.RegisterInstance<IGameTiming>(clock, overwrite: true);
            di.RegisterInstance<IBaseServer>(new Mock<IBaseServer>().Object, overwrite: true);
            di.Register<IPlayerManager, PlayerManager>(overwrite: true);
            di.Register<ISharedPlayerManager, PlayerManager>(overwrite: true);
        }).RegisterComponents(c =>
        {
            c.RegisterClass<Physics3DComponent>();
            c.RegisterClass<DeckSliceComponent>();
        }).RegisterEntitySystems(s => s.LoadExtraSystemType<Physics3DSystem>()).InitializeInstance();
        var config = sim.Resolve<IConfigurationManager>();
        config.SetCVar(CVars.NetPVS,true);
        config.SetCVar(CVars.NetPvsAsync,false);
        config.SetCVar("server_performance.pvs_dense_chunks",true);
        config.SetCVar("server_performance.pvs_compact_history",true);
        var entities = sim.Resolve<IEntityManager>();
        var players = (PlayerManager)sim.Resolve<IPlayerManager>();
        var maps = entities.System<SharedMapSystem>();
        var pvs = entities.System<PvsSystem>();
        var physics = entities.System<Physics3DSystem>();
        var (map,id) = sim.CreateMap();
        var (map2,id2) = sim.CreateMap();
        var origin = new EntityCoordinates(map,new Vector2(1,1));
        var ship = entities.SpawnAttachedTo(null, origin);
        var hull = entities.AddComponent<Physics3DComponent>(ship);
        hull.Shape = Shape3D.Hull;
        hull.Fixed = true;
        hull.GravityScale = 0;
        for(var level=0; level<2; level++)
        for(var y=0;y<6;y++)
        for(var x=0;x<6;x++)
            hull.Cells.Add(new DeckCell(x,y,level));
        var ball = entities.SpawnAttachedTo(null,new EntityCoordinates(map,new Vector2(3.5f,3.5f)));
        var sphere = entities.AddComponent<Physics3DComponent>(ball);
        sphere.Shape = Shape3D.Sphere;
        sphere.Z = 5;
        sphere.Size = new Vector3(.5f);
        var remote = entities.SpawnAttachedTo(null,new EntityCoordinates(map2,new Vector2(3.5f,3.5f)));
        var free = entities.AddComponent<Physics3DComponent>(remote);
        free.Z = 5;
        free.Velocity = Vector3.UnitX;
        physics.Update(1f/30);
        check(!physics.Enabled && physics.WorldCount==0 && sphere.Z==5,"disabled switch leaves ordinary simulation alone");
        config.SetCVar(Physics3DCVars.Enabled,true);
        for (var i=0;i<60;i++) physics.Update(1f/30);
        check(physics.WorldCount==2 && physics.BodyCount==3 && physics.Steps==240,"independent worlds with two 60 Hz substeps at 30 ticks");
        check(Math.Abs(sphere.Z-3.25f)<.02f && free.Z < -10,"solver isolation across maps");
        check(Math.Abs(entities.GetComponent<TransformComponent>(remote).LocalPosition.X-5.5f)<.01f,"XY projection via TransformComponent");
        maps.SetPaused(id2,true);
        var oldZ=free.Z;
        physics.Update(1f/30);
        check(oldZ==free.Z,"paused map does not advance");
        maps.SetPaused(id2,false);
        var grid = maps.CreateGridEntity(id2);
        maps.SetTiles(grid,[(new Vector2i(-2,-3),new Tile(1)),(new Vector2i(-1,-3),new Tile(1))]);
        var snapshot=physics.CaptureDeck(grid.Owner,3);
        check(snapshot.Count==2 && snapshot.All(x=>x.Deck==3 && x.Y==-3),"capture negative legacy grid indices");

        var sessions = new DummySession[4];
        var eyes = new DeckSliceComponent[4];
        for (var i=0;i<4;i++)
        {
            var user = (DummySession)players.AddDummySession(new NetUserId(Guid.NewGuid()),"eye"+i);
            user.Status = SessionStatus.InGame;
            user.AttachedEntity = entities.SpawnAttachedTo(null,origin);
            eyes[i] = entities.AddComponent<DeckSliceComponent>(user.AttachedEntity.Value);
            eyes[i].Deck=i%2;
            players.UpdateState(user);
            sessions[i]=user;
        }
        var sign = entities.SpawnAttachedTo(null,new EntityCoordinates(ship,Vector2.One));
        entities.AddComponent<DeckSliceComponent>(sign).Deck=1;
        var child = entities.SpawnAttachedTo(null,new EntityCoordinates(sign,Vector2.One));
        for (var i=0;i<140;i++)
            entities.SpawnAttachedTo(null,origin);
        void Send()
        {
            physics.Update(1f/30);
            pvs.Update(1f/30);
            pvs.SendGameStates(sessions);
            pvs.ProcessDisconnections();
            clock.CurTick+=1;
        }
        bool Sees(int viewer, EntityUid target)
        {
            var ptr = entities.GetComponent<MetaDataComponent>(target).PvsData;
            return pvs.PlayerData[sessions[viewer]].DataMemory.GetRef(ptr.Index).LastSeen == clock.CurTick-1;
        }
        config.SetCVar("server_performance.initial_states_per_tick", 1);
        for (var i = 0; i < 4; i++)
        {
            Send();
            check(pvs.PlayerData.Count == i+1 && Sees(0,ship), $"join wave {i+1} keeps the first session current");
        }
        config.SetCVar("server_performance.initial_states_per_tick", 0);
        for(var i=0;i<8;i++) Send();
        check(!Sees(0,ball) && Sees(1,ball) && Sees(0,ship) && Sees(1,ship),"vertical PVS selects visible bodies and keeps common hull");
        check(Sees(1,sign) && Sees(1,child) && !Sees(0,child),"mounted visual and children inherit deck");
        physics.EditHull(ship,[new DeckCell(2,2,1,DeckTile.Empty)]);
        for(var i=0;i<60;i++) Send();
        check(Math.Abs(sphere.Z-.25f)<.02f && Sees(0,ball) && !Sees(1,ball),"real ECS breach updates floor visibility");
        eyes[0].Deck=1;
        Send();
        check(!Sees(0,ball) && Sees(0,child),"changing observer deck refreshes PVS");
        config.SetCVar(Physics3DCVars.Enabled,false);
        Send();
        check(physics.WorldCount==0 && Sees(0,ball) && Sees(0,child),"disabling releases solvers and PVS filters");
        config.SetCVar(Physics3DCVars.Enabled,true);
        Send();
        check(physics.BodyCount==3 && Math.Abs(physics.GetMass(ship)-3550)<.1f,"reactivation keeps edited hull");
        var serializer=sim.Resolve<ISerializationManager>();
        var snapshot3D=serializer.WriteValue(hull);
        var loaded=serializer.Read<Physics3DComponent>(snapshot3D);
        check(loaded.Cells.Count==71 && loaded.Fixed && loaded.Shape==Shape3D.Hull &&
              !loaded.Cells.Any(cell=>cell.X==2 && cell.Y==2 && cell.Deck==1),
            "Robust serializer round-trips the edited deck layout");
        var command = new Physics3DCommand();
        sim.Collection.InjectDependencies(command);
        var shell = new Mock<IConsoleShell>();
        var output = new List<string>();
        shell.SetupGet(s=>s.IsLocal).Returns(true);
        shell.Setup(s=>s.WriteLine(It.IsAny<string>())).Callback<string>(line=>output.Add(line));
        shell.Setup(s=>s.WriteError(It.IsAny<string>())).Callback<string>(error=>throw new Exception(error));
        void Cmd(string text) => command.Execute(shell.Object,text,text.Split(' '));
        Cmd($"ship {id.Value} 100 100 0 6 6 3 fixed");
        string hullId = output[^1].Split(' ')[1].TrimEnd('.');
        Cmd($"ball {id.Value} 102.5 102.5 8");
        string ballId = output[^1].Split(' ')[1].TrimEnd('.');
        for (var i=0;i<60;i++) physics.Update(1f/30);
        Cmd($"inspect {ballId}");
        var result=physics.Raycast(id,new Vector3(102.5f,102.5f,10),-Vector3.UnitZ,15)!.Value;
        check(Math.Abs(result.Position.Z-6.5)<.02 && physics.BodyCount==5,"operator creates a physical three-deck ship and drops a body");
        Cmd($"tile {hullId} 2 2 2 empty");
        for (var i=0;i<60;i++) physics.Update(1f/30);
        check(Math.Abs(physics.GetMotion(result.Entity).Position.Z-3.25)<.02,"operator breaches the deck and the sphere falls one storey");
        Cmd($"impulse {ballId} 1 0 0");
        Cmd($"ray {id.Value} 102.5 102.5 10 0 0 -1 20");
        Cmd("stats");
        check(output[^1].Contains("bodies=5"),"console telemetry");
        foreach (var line in output) Console.WriteLine("CONSOLE "+line);
        entities.TryGetEntity(NetEntity.Parse(hullId),out var spawned);
        entities.DeleteEntity(result.Entity);
        entities.DeleteEntity(spawned);
        var sample = physics.SpawnBody(id,
            new BodySpec3D(Shape3D.Hull, default, GravityScale:0, Rotation:Rotation3D.Yaw),
            new Motion3D(new Vector3(150,0,0),Quaternion.Identity,Vector3.UnitX,new Vector3(0,0,1)),
            [new DeckCell(0,0,0,DeckTile.Wall),new DeckCell(0,0,1),new DeckCell(1,0,1)]);
        check(physics.SplitHull(sample).Count==0,"wall supports the upper deck");
        var fixture = entities.SpawnAttachedTo(null,new EntityCoordinates(sample,new Vector2(.5f,.5f)));
        entities.AddComponent<DeckSliceComponent>(fixture).Deck=0;
        physics.EditHull(sample,[new DeckCell(0,0,0)]);
        var m0 = physics.GetMass(sample);
        var pieces = physics.SplitHull(sample);
        check(pieces.Count==1 && Math.Abs(physics.GetMass(sample)+physics.GetMass(pieces[0])-m0)<.01f,
            "breached support splits decks without losing mass");
        check(entities.GetComponent<TransformComponent>(fixture).ParentUid==pieces[0],"mounted child follows detached part");
        check(Vector3.Distance(physics.GetMotion(sample).Velocity,physics.GetMotion(pieces[0]).Velocity)<.001f,
            "split preserves rotating reference frame");
        physics.Impulse(pieces[0],new Vector3(0,0,-100));
        physics.Update(1f/30);
        check(physics.GetMotion(pieces[0]).Position.Z<-.05f && Math.Abs(physics.GetMotion(sample).Position.Z)<.001f,
            "detached decks move independently");
        entities.DeleteEntity(pieces[0]);
        entities.DeleteEntity(sample);
        entities.DeleteEntity(remote);
        entities.DeleteEntity(map2);
        Send();
        check(physics.WorldCount==1 && physics.BodyCount==2,"map cleanup");
        foreach(var session in sessions) players.SetStatus(session,SessionStatus.Disconnected);
        pvs.ProcessDisconnections();
        entities.DeleteEntity(map);
        physics.Update(1f/30);
        check(physics.BodyCount==0 && physics.WorldCount==0,"deleting last map releases all native bodies");
    }
}
