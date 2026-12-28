using System.Diagnostics;
using System.Numerics;
using Robust.Server.Physics3D;
using Robust.Shared.GameObjects;
using BepuUtilities;

static EntityUid Id(int n) => new(n);
static Motion3D At(float x, float y, float z, Vector3 velocity = default)
    => new(new Vector3(x,y,z), Quaternion.Identity, velocity);
static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}
static void Tick(PhysicsWorld3D world, int n = 180)
{
    for (var i = 0; i < n; i++) world.Step(1f / 60);
}
static DeckLayout Decks(int levels, int size = 8) => new(
    from z in Enumerable.Range(0,levels) from x in Enumerable.Range(0,size)
    from y in Enumerable.Range(0,size) select new DeckCell(x,y,z));
var hull = new BodySpec3D(Shape3D.Hull, default, GravityScale:0, Rotation:Rotation3D.Yaw);
var ball = new BodySpec3D(Shape3D.Sphere, new Vector3(.5f), Continuous:true);
if (args.Contains("--load"))
{
    using var threads = new ThreadDispatcher(4);
    foreach (var n in new[] {1000, 10000, 50000, 100000})
    {
        using var world = new PhysicsWorld3D(new Vector3(0,0,-9.81f), threads);
        var timer = Stopwatch.StartNew();
        world.Add(Id(n+1), new BodySpec3D(Shape3D.Box, new Vector3(400,400,1), Fixed:true), At(158,158,-.5f));
        for (var i=0; i<n; i++)
            world.Add(Id(i+1), ball with { Continuous=false }, At(i%317, i/317, 2f + i%7 * .05f));
        var setup = timer.Elapsed.TotalMilliseconds;
        Tick(world, 12);
        var samples = new double[120];
        var allocated = GC.GetTotalAllocatedBytes(true);
        var maxActive = 0;
        for (var i=0; i<samples.Length; i++)
        {
            timer.Restart();
            world.Step(1f/60);
            samples[i] = timer.Elapsed.TotalMilliseconds;
            maxActive = Math.Max(maxActive, world.ActiveCount);
        }
        var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant($"LOAD count={n} workers=4 setupMs={setup:F2} meanMs={samples.Average():F3} p95Ms={samples[113]:F3} maxMs={samples[^1]:F3} maxActive={maxActive} allocBytes={bytes}"));
        Check(world.Count == n+1 && Math.Abs(world.GetMotion(Id(n)).Position.Z-.25f)<.015f, "load landed " + n);
    }
    return;
}

using (var world = new PhysicsWorld3D(new Vector3(0,0,-9.81f)))
{
    var floor = Decks(3);
    world.Add(Id(1), hull with { Fixed = true }, At(0,0,0), floor);
    Check(world.ShapeCount(Id(1))==3 && Math.Abs(world.Mass(Id(1))-9600)<.1f, "192 floor tiles become three solid slabs");
    world.Add(Id(2), ball, At(2.5f,2.5f,7));
    Tick(world);
    Check(Math.Abs(world.GetMotion(Id(2)).Position.Z-6.25f)<.01f, "upper deck supports falling sphere");
    floor.Set(new DeckCell(2,2,2,DeckTile.Empty));
    world.RebuildHull(Id(1),floor);
    Tick(world);
    Check(Math.Abs(world.GetMotion(Id(2)).Position.Z-3.25f)<.01f, "sleeping sphere falls through breached floor onto lower deck");
    var hit = world.Raycast(new Vector3(2.5f,2.5f,9),-Vector3.UnitZ,15,Id(2));
    Check(hit.HasValue && hit.Value.Entity==Id(1) && Math.Abs(hit.Value.Position.Z-3)<.001f, "ray passes through hole");
    world.Add(Id(3),ball,At(5,5,12,new Vector3(0,0,-500)));
    Tick(world,2);
    Check(world.GetMotion(Id(3)).Position.Z>=5.98f,"continuous collision with a thin deck");
    world.Add(Id(4),new BodySpec3D(Shape3D.Capsule,new Vector3(.5f,.5f,1.8f),Rotation:Rotation3D.Locked),At(1,1,8));
    Tick(world);
    Check(Math.Abs(world.GetMotion(Id(4)).Position.Z-6.9f)<.015f,"upright capsule");
    world.Add(Id(5),hull with {Fixed=true},At(100,0,0),Decks(1));
    world.Add(Id(6),ball,At(102,2,1));
    Tick(world);
    Check(!world.Awake(Id(6)), "unrelated body is asleep");
    world.Remove(Id(1));
    Tick(world,30);
    Check(world.GetMotion(Id(4)).Position.Z < 6 && !world.Awake(Id(6)),
        "removing support wakes nearby bodies without waking the other ship");
}
using (var world = new PhysicsWorld3D(Vector3.Zero))
{
    var floor = Decks(2);
    world.Add(Id(1),hull,At(0,0,0),floor);
    world.Add(Id(2),hull,At(0,0,9),floor);
    world.Impulse(Id(1),new Vector3(6400,0,0));
    Tick(world,60);
    Check(Math.Abs(world.GetMotion(Id(1)).Position.X-1)<.01f && world.GetMotion(Id(2)).Position.X==0,"separated ships pass at different heights");
    world.Impulse(Id(1),new Vector3(0,6400,0),new Vector3(9,4,0));
    Tick(world,10);
    var old = world.GetMotion(Id(1));
    Check(old.AngularVelocity.Z>0 && old.AngularVelocity.X==0,"off-centre thrust rotates ship around vertical axis");
    floor.Set(new DeckCell(-1,-1,0,DeckTile.Wall));
    world.RebuildHull(Id(1),floor);
    var changed = world.GetMotion(Id(1));
    Check(Vector3.Distance(old.Position, changed.Position)<1e-4f && Vector3.Distance(old.Velocity, changed.Velocity)<1e-4f,"editing preserves world origin and velocity");
    world.Dock(Id(1),Id(2));
    Tick(world,90);
    Check(float.IsFinite(world.GetMotion(Id(1)).Position.X) && world.GetMotion(Id(2)).Position.X>.1f && world.DockCount==1, "vertical docking transfers motion");
    Check(world.Undock(Id(1),Id(2)) && world.DockCount==0, "undocking");
    world.Dock(Id(1),Id(2));
    world.Remove(Id(1));
    Check(world.Count==1 && world.DockCount==0, "deleting docked body frees joints");
}
using (var world = new PhysicsWorld3D(Vector3.Zero))
{
    var large = Decks(4,64);
    world.Add(Id(1),hull,At(0,0,0),large);
    Check(world.ShapeCount(Id(1))==64 && world.Raycast(new Vector3(20,20,20),-Vector3.UnitZ,30)?.Entity==Id(1),"large compound and accelerated raycast");
    for(var i=0;i<100;i++)
    {
        large.Set(new DeckCell(-1,0,0,i%2==0?DeckTile.Wall:DeckTile.Empty));
        world.RebuildHull(Id(1),large);
    }
    Check(world.ShapeCount(Id(1))==64 && large.Count==16384,"100 construction edits and shape recycling");
}

using (var world = new PhysicsWorld3D(Vector3.Zero))
{
    var floor = Decks(1,4);
    world.Add(Id(1),hull,At(0,0,0,new Vector3(3,0,0)),floor);
    world.Add(Id(2),hull,At(5,0,0),floor);
    Tick(world,60);
    Check(world.GetMotion(Id(2)).Velocity.X>1 && world.GetMotion(Id(1)).Position.X<2.1,
        "same-height hulls collide and transfer momentum");
}
SectionScenarios.Run(Check);
DeckScenarios.Run(Check);
ServerBatchScenarios.Run(Check);
ServerScenarios.Run(Check);
