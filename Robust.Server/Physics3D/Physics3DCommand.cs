using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Robust.Shared.Console;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;

namespace Robust.Server.Physics3D;

/// <summary>Local operator controls for the optional spatial simulation.</summary>
public sealed partial class Physics3DCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _entities = default!;
    public string Command => "physics3d";
    public string Description => "Inspect and build server-side 3D bodies and multideck hulls.";
    public string Help => """
        physics3d stats
        physics3d ship MAP X Y Z WIDTH DEPTH DECKS [fixed]
        physics3d ball MAP X Y Z [PROTOTYPE]
        physics3d inspect NET
        physics3d tile NET X Y DECK floor|wall|empty
        physics3d import NET GRID_NET DECK
        physics3d split NET
        physics3d breach NET X Y LOWER_DECK UPPER_DECK RADIUS
        physics3d mount NET X Y DECK VISUAL_PROTOTYPE
        physics3d view NET DECK|reset
        physics3d impulse NET IX IY IZ [WORLD_X WORLD_Y WORLD_Z]
        physics3d dock NET NET
        physics3d undock NET NET
        physics3d ray MAP X Y Z DX DY DZ LENGTH
        """;

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (!shell.IsLocal)
        {
            shell.WriteError("This command is restricted to the local server console.");
            return;
        }

        var system = _entities.System<Physics3DSystem>();
        if (args.Length == 0)
        {
            shell.WriteLine(Help);
            return;
        }

        int Number(int i) => int.Parse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture);
        float Scalar(int i)
        {
            var f = float.Parse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            if (!float.IsFinite(f) || Math.Abs(f) > 1000000)
                throw new ArgumentOutOfRangeException(nameof(args));
            return f;
        }
        Vector3 Point(int i) => new(Scalar(i), Scalar(i+1), Scalar(i+2));
        EntityUid Find(int i)
        {
            if (NetEntity.TryParse(args[i], out var net) && _entities.TryGetEntity(net, out var uid) &&
                _entities.EntityExists(uid))
                return uid.Value;
            throw new ArgumentException($"Unknown network entity {args[i]}.");
        }
        void Created(EntityUid uid) => shell.WriteLine($"Created {_entities.GetNetEntity(uid)}.");

        if (args[0] == "stats")
        {
            shell.WriteLine($"enabled={system.Enabled} maps={system.WorldCount} bodies={system.BodyCount} " +
                $"active={system.ActiveCount} steps={system.Steps} lastMs={system.LastStepMilliseconds:F3} " +
                $"rust={DeckLayout.RustSections.Active} sections={DeckLayout.RustSections.Calls} splits={DeckLayout.RustSections.PiecesCalls} " +
                $"rankBatches={ServerBatch.Ranks} airBatches={ServerBatch.Samples} " +
                $"gasShares={ServerBatch.ShareCalls} paths={ServerBatch.PathCalls} parallelRegions={PhysicsWorld3D.DeckTerrain.ParallelRegions} gasWindows={ServerBatch.BatchCalls} reused={ServerBatch.BatchHits} gasRegions={ServerBatch.GasRegions}");
            return;
        }
        if (!system.Enabled)
        {
            shell.WriteError("Enable physics3d.enabled first.");
            return;
        }

        try
        {
            switch (args[0])
            {
                case "ship" when args.Length == 8 || args.Length == 9 && args[8] == "fixed":
                {
                    var width = Number(5);
                    var depth = Number(6);
                    var count = Number(7);
                    if (width is < 1 or > 256 || depth is < 1 or > 256 || count is < 1 or > 64 ||
                        width * depth * count > 100000)
                        throw new ArgumentException("Expected 1..256 cells per side, 1..64 decks and up to 100000 cells.");
                    var cells = new List<DeckCell>(width * depth * count);
                    for (var z = 0; z < count; z++)
                    for (var y = 0; y < depth; y++)
                    for (var x = 0; x < width; x++)
                        cells.Add(new DeckCell(x, y, z, x == 0 && y == 0 && z + 1 < count
                            ? DeckTile.Wall : DeckTile.Floor));
                    Created(system.SpawnBody(new MapId(Number(1)), new BodySpec3D(Shape3D.Hull, default,
                        GravityScale: 0, Rotation: Rotation3D.Yaw, Fixed: args.Length == 9),
                        new Motion3D(Point(2), Quaternion.Identity), cells));
                    break;
                }
                case "ball" when args.Length is 5 or 6:
                    Created(system.SpawnBody(new MapId(Number(1)),
                        new BodySpec3D(Shape3D.Sphere, new Vector3(.5f), Continuous: true),
                        new Motion3D(Point(2), Quaternion.Identity), prototype: args.Length == 6 ? args[5] : null));
                    break;
                case "inspect" when args.Length == 2:
                {
                    var uid = Find(1);
                    var state = system.GetMotion(uid);
                    shell.WriteLine($"mass={system.GetMass(uid):F3} xyz={state.Position} " +
                        $"velocity={state.Velocity} angular={state.AngularVelocity} orientation={state.Orientation}");
                    break;
                }
                case "tile" when args.Length == 6:
                    if (!Enum.TryParse<DeckTile>(args[5], true, out var tile) || !Enum.IsDefined(tile))
                        throw new ArgumentException("Expected floor, wall or empty.");
                    system.EditHull(Find(1), [new DeckCell(Number(2), Number(3), Number(4), tile)]);
                    break;
                case "import" when args.Length == 4:
                    if (!_entities.HasComponent<Robust.Shared.Map.Components.MapGridComponent>(Find(2)))
                        throw new ArgumentException("Expected an existing grid.");
                    system.EditHull(Find(1), system.CaptureDeck(Find(2), Number(3)));
                    break;
                case "breach" when args.Length == 7:
                {
                    var broken = system.Breach(Find(1), Number(2), Number(3), Number(4), Number(5), Number(6));
                    foreach (var fragment in broken)
                        Created(fragment);
                    shell.WriteLine($"Breach complete. Fragments={broken.Count}.");
                    break;
                }
                case "split" when args.Length == 2:
                    var fragments = system.SplitHull(Find(1));
                    foreach (var fragment in fragments)
                        Created(fragment);
                    shell.WriteLine($"Split off {fragments.Count} additional hulls.");
                    break;
                case "mount" when args.Length == 6:
                    Created(system.MountVisual(Find(1), args[5], new Vector2(Scalar(2), Scalar(3)), Number(4)));
                    break;
                case "view" when args.Length == 3:
                    system.SetViewDeck(Find(1), args[2] == "reset" ? null : Number(2));
                    break;
                case "impulse" when args.Length is 5 or 8:
                    system.Impulse(Find(1), Point(2), args.Length == 8 ? Point(5) : null);
                    break;
                case "dock" when args.Length == 3:
                    system.Dock(Find(1), Find(2));
                    break;
                case "undock" when args.Length == 3:
                    if (!system.Undock(Find(1), Find(2)))
                        shell.WriteError("No matching dock.");
                    break;
                case "ray" when args.Length == 9:
                {
                    var hit = system.Raycast(new MapId(Number(1)), Point(2), Point(5), Scalar(8));
                    shell.WriteLine(hit is { } h
                        ? $"hit={_entities.GetNetEntity(h.Entity)} xyz={h.Position} normal={h.Normal} distance={h.Distance}"
                        : "No hit.");
                    break;
                }
                default:
                    shell.WriteError(Help);
                    break;
            }
        }
        catch (Exception e) when (e is ArgumentException or FormatException or OverflowException or
                                  InvalidOperationException or KeyNotFoundException)
        {
            shell.WriteError(e.Message);
        }
    }
}
