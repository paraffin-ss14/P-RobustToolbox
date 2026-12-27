using System.Numerics;
using Robust.Server.Physics3D;
using Robust.Shared.GameObjects;

static class DeckScenarios
{
    internal static void Run(Action<bool, string> check)
    {
        using var world = new PhysicsWorld3D(-Vector3.UnitZ * 9.81f);
        var owner = new EntityUid(1);
        var actor = new EntityUid(2);
        var surface = world.CreateDeckTerrain(owner);
        foreach (var x in new[] {-33, -32, -1, 0, 31, 32})
            surface.Set(new DeckCell(x, -1, 0));
        check(surface.Flush() == 4 && surface.RegionCount == 4 && surface.Flush() == 0,
            "signed 32-cell regions and no duplicate rebuilds");
        check(!surface.Set(new DeckCell(-1, -1, 0)) && surface.Flush() == 0, "no-op edits");
        surface.Set(new DeckCell(-1, -1, 1));
        surface.Set(new DeckCell(-32, -1, 0, DeckTile.Wall));
        check(surface.Flush() == 2 && surface.Mass == 450 && surface.Count == 7, "separate decks and wall mass");
        var origin = new Vector3(-.5f, -.5f, 4);
        var hit = world.Raycast(origin, -Vector3.UnitZ, 6);
        check(hit?.Entity == owner && MathF.Abs(hit.Value.Distance - 1) < .001f &&
            world.Raycast(origin, -Vector3.UnitZ, 6, owner) == null, "terrain raycast and owner exclusion");
        world.Add(actor, new BodySpec3D(Shape3D.Sphere, new Vector3(.5f), Continuous: true),
            new Motion3D(origin, Quaternion.Identity));
        for (var i = 0; i < 240; i++) world.Step(1f / 60);
        check(!world.Awake(actor) && MathF.Abs(world.GetMotion(actor).Position.Z - 3.25f) < .02f,
            "sleeping object rests on upper region");
        surface.Set(new DeckCell(-1, -1, 1, DeckTile.Empty));
        check(surface.Flush() == 1 && surface.RegionCount == 4 && world.Awake(actor),
            "deleting last upper tile wakes supported objects");
        for (var i = 0; i < 180; i++) world.Step(1f / 60);
        check(MathF.Abs(world.GetMotion(actor).Position.Z - .25f) < .02f, "landing on lower deck");
        world.Remove(actor);
        for (var i = 0; i < 500; i++)
        {
            surface.Set(new DeckCell(32, -1, 0, i % 2 == 0 ? DeckTile.Empty : DeckTile.Floor));
            if (surface.Flush() != 1) throw new Exception("unrelated region rebuilt");
        }
        check(surface.Count == 6 && surface.Mass == 400 && surface.ShapeCount == 6, "500 region replacements");
        foreach (var x in new[] {-33, -32, -1, 0, 31, 32})
            surface.Set(new DeckCell(x, -1, 0, DeckTile.Empty));
        check(surface.Flush() == 4 && surface.RegionCount == 0 && surface.Mass == 0 &&
            surface.ShapeCount == 0 && world.Raycast(origin, -Vector3.UnitZ, 6) == null, "empty interior");

        var layout = new DeckLayout(Array.Empty<DeckCell>());
        for (var z = 0; z < 2; z++)
        for (var y = -16; y < 16; y++)
        for (var x = -16; x < 16; x++)
            layout.Set(new DeckCell(x, y, z));
        var pieces = layout.ConnectedPieces();
        check(pieces.Count == 2 && pieces[0].Count == 1024 && pieces[0][0].Deck == 0,
            "separate decks and deterministic equal-size tie");
        layout.Set(new DeckCell(-1, 0, 0, DeckTile.Wall));
        check(layout.ConnectedPieces().Single().Count == 2048, "bridge between levels");
        var native = Environment.GetEnvironmentVariable("P_DECK_RUST");
        if (native is "on" or "verify")
            check(DeckLayout.RustSections.Active && DeckLayout.RustSections.Calls > 0 &&
                DeckLayout.RustSections.PiecesCalls > 0, "native geometry and connectivity executed");
    }
}
