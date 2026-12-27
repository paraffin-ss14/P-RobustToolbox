using System.Numerics;
using Robust.Server;
using Robust.Server.Physics3D;
using Robust.Shared.GameObjects;

static class ServerBatchScenarios
{
    private static void Simulation(Action<bool, string> check)
    {
        if (ServerBatch.Native)
        {
            var window = new ServerBatch.GasWindow(1);
            for (var i=0; i<128; i++) window.Add([8f], [0f], 4);
            window.Compute([2f], .0001f, true);
            float[] lhsGas = [8f], rhsGas = [0f];
            check(window.TryCommit(127,lhsGas,rhsGas,4,false,false,true,out var flow) &&
                flow == new ServerBatch.Flux(2,2,4,0) && lhsGas[0] == 6 && rhsGas[0] == 2, "independent gas regions");
            check(!window.TryCommit(126,lhsGas,rhsGas,4,false,false,true,out _), "reject stale gas");
            Span<int> route = stackalloc int[3];
            var count = ServerBatch.FindPath([new(0,0,2),new(1,0,3),new(2,0,3)],
                [new(2,11),new(1,1),new(2,1)],0,2,route);
            check(count == 3 && route.SequenceEqual([0,1,2]), "native A* takes lower-cost route");
        }
        var a = new float[] { 12, 0, .000001f };
        var b = new float[] { 0, 8, 0 };
        var flux = ServerBatch.ShareGas(a,b,[2,4,1],4,.0001f,false,false,true);
        check(flux == new ServerBatch.Flux(1,5,6,8) && a[0]==9 && b[1]==6, "LINDA heat and species flux");

        using var first = new PhysicsWorld3D(Vector3.Zero);
        using var second = new PhysicsWorld3D(Vector3.Zero);
        var terrain = first.CreateDeckTerrain(new EntityUid(72));
        var target = second.CreateDeckTerrain(new EntityUid(73));
        var lhs = new UpperHull();
        var rhs = new UpperHull();
        terrain.Set(new DeckCell(0,0,1,DeckTile.Wall));
        target.Set(new DeckCell(0,0,2));
        terrain.Flush();
        target.Flush();
        lhs.Rebuild(terrain);
        rhs.Rebuild(target);
        var p1 = new UpperHull.Pose(Vector2.Zero,0,new(12,0),0,Vector2.Zero);
        var p2 = new UpperHull.Pose(new(2,0),0,Vector2.Zero,0,new(2,0));
        check(!UpperHull.Contact(lhs,p1,rhs,p2,.25f,out _),"neighbouring heights clear each other");
        target.Set(new DeckCell(0,0,1));
        target.Flush();
        rhs.Rebuild(target);
        check(UpperHull.Contact(lhs,p1,rhs,p2,.25f,out var hit) && hit.Normal == Vector2.UnitX &&
            MathF.Abs(hit.Time - 1f/12) < .00001f, "swept deck contact at expected time");
        check(!UpperHull.Contact(lhs,p1 with { Velocity = -p1.Velocity },rhs,p2,.25f,out _),
            "receding decks receive no second impulse");
        check(UpperHull.Contact(lhs,p1,rhs,p2 with { Yaw = .25f },.25f,out _), "rotated upper deck contact");
        for (var y = 0; y < 64; y++)
        for (var x = -64; x < 64; x++)
            terrain.Set(new DeckCell(x,y,3));
        check(terrain.Flush() == 8 && terrain.Count == 8193 && terrain.Mass == 409750,
            "eight independent regions merge before deterministic BEPU commit");
    }

    internal static void Run(Action<bool,string> check)
    {
        Simulation(check);
        var random = new Random(2761);
        var points = new ServerBatch.Point[256];
        var ranks = new ServerBatch.Distance[256];
        for (var i = 0; i < points.Length; i++)
            points[i] = new(new Vector2(random.NextSingle(),random.NextSingle()) * 200 - Vector2.One * 100,
                new Vector2(i-80, i%25 - 10));
        var eye = new ServerBatch.Point(new Vector2(9,-3), new Vector2(-4,7));
        foreach (var n in new[]{1,15,16,34,256})
        {
            ServerBatch.Rank(points.AsSpan(0,n),eye,1.3f,ranks.AsSpan(0,n));
            for (var i=0;i<n;i++)
            {
                var delta = Vector2.Abs(points[i].Local - eye.Local);
                if (ranks[i].Squared != (eye.World - points[i].World).LengthSquared() ||
                    ranks[i].Chebyshev != Math.Max(delta.X, delta.Y)/1.3f)
                    throw new Exception("mismatched spatial ranks");
            }
        }
        check(true,"spatial distances agree for 1 to 256 chunks");
        var gases = new float[768];
        var left = new float[gases.Length];
        var samples = new float[gases.Length];
        for(var i=0;i<gases.Length;i++)
            gases[i] = i%5==0 ? .000001f : random.NextSingle()*100;
        ServerBatch.AirSamples(gases,left,samples,.08f,.00001f);
        for(var i=0;i<gases.Length;i++)
        {
            var removed = gases[i]*.08f;
            var kept = gases[i]-removed;
            if (left[i] != (kept<.00001f?0:kept) || samples[i] != (removed<.00001f?0:removed))
                throw new Exception("gas balance");
        }
        check(true,"moles split in both directions with trace gas thresholds");
        if (Environment.GetEnvironmentVariable("P_DECK_RUST") is "on" or "verify")
            check(DeckLayout.RustSections.Active && ServerBatch.Ranks>0 && ServerBatch.Samples>0,
                "native spatial and atmosphere calls verified");

        using var world = new PhysicsWorld3D(Vector3.Zero);
        var uid = new EntityUid(111);
        var shape = new BodySpec3D(Shape3D.Hull,default,GravityScale:0,Rotation:Rotation3D.Yaw);
        var layout = new DeckLayout([]);
        for (var y=-16;y<16;y++)
        for (var x=-16;x<16;x++)
            layout.Set(new DeckCell(x,y,0, ((x+y)&1)==0 ? DeckTile.Wall : DeckTile.Floor));
        var initial = new Motion3D(new Vector3(3,5,7), Quaternion.Identity, new Vector3(2,-1,0), new Vector3(0,0,.4f));
        world.Add(uid,shape,initial,layout);
        var mass = world.Mass(uid);
        for (var step=0;step<80;step++)
        {
            var hole = step%2==0;
            var x = (step/2)%16-8;
            var y = (step/2)/16-8;
            layout.Set(new DeckCell(x,y,0,hole ? DeckTile.Empty : ((x+y)&1)==0 ? DeckTile.Wall : DeckTile.Floor));
            world.RebuildHull(uid, layout);
            for (var dx=-1;dx<=1;dx++)
            {
                var hit = world.Raycast(initial.Position+new Vector3(x+dx+.5f,y+.5f,6),-Vector3.UnitZ,10);
                if (hole && dx==0)
                {
                    if(hit!=null) throw new Exception("stale spatial hit");
                }
                else if (hit?.Entity != uid || Math.Abs(hit.Value.Distance - (((x+y+dx)&1)==0 ? 3.15f : 6f))>.002f)
                    throw new Exception("lost spatial hit");
            }
        }
        var state=world.GetMotion(uid);
        check(world.HullRefits>=70 && world.ShapeCount(uid)==1024 && world.Mass(uid)==mass &&
            Vector3.Distance(initial.Position,state.Position)<.001f && Vector3.Distance(initial.Velocity,state.Velocity)<.001f,
            "80 moving hull edits preserve contacts, mass and velocity");
        var remove=layout.Cells().Skip(5).ToArray();
        foreach(var cell in remove) layout.Set(new DeckCell(cell.X,cell.Y,cell.Deck,DeckTile.Empty));
        world.RebuildHull(uid,layout);
        check(world.ShapeCount(uid)==5,"refit falls back on large changes");
    }
}
