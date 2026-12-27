using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using BepuUtilities;
using Robust.Server.GameObjects;
using Robust.Server.GameStates;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Dependency = Robust.Shared.IoC.DependencyAttribute;

namespace Robust.Server.Physics3D;

[CVarDefs]
public static class Physics3DCVars
{
    public static readonly CVarDef<bool> Enabled = CVarDef.Create("physics3d.enabled", false, CVar.SERVERONLY);
    public static readonly CVarDef<float> Gravity = CVarDef.Create("physics3d.gravity", 9.81f, CVar.SERVERONLY);
    public static readonly CVarDef<int> Workers = CVarDef.Create("physics3d.workers", 1, CVar.SERVERONLY);
    public static readonly CVarDef<float> SlowStep = CVarDef.Create("physics3d.slow_step_ms", 0f, CVar.SERVERONLY);
}

public sealed partial class Physics3DSystem : EntitySystem
{
    [Dependency] private IConfigurationManager _config = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedPhysicsSystem _planar = default!;
    [Dependency] private SharedMapSystem _maps = default!;
    [Dependency] private PvsSystem _pvs = default!;

    private const float StepTime = 1f / 60;
    private readonly Dictionary<MapId, PhysicsWorld3D> _worlds = new();
    private readonly List<(EntityUid Uid, Physics3DComponent Body)> _pending = new();
    private readonly List<MapId> _empty = new();
    private ThreadDispatcher? _dispatcher;
    private float _remaining;
    private float _gravity;
    private float _slowStep;
    private int _workers = 1;
    private bool _enabled;
    private bool _running;

    public bool Enabled => _enabled;
    public int WorldCount => _worlds.Count;
    public int BodyCount => _worlds.Values.Sum(w => w.Count);
    public int ActiveCount => _worlds.Values.Sum(w => w.ActiveCount);
    public double LastStepMilliseconds { get; private set; }
    public long Steps { get; private set; }

    public override void Initialize()
    {
        base.Initialize();
        UpdatesBefore.Add(typeof(PhysicsSystem));
        SubscribeLocalEvent<Physics3DComponent, ComponentShutdown>(OnShutdown);
        SubscribeLocalEvent<DeckSliceComponent, ComponentShutdown>(OnSliceShutdown);
        SubscribeLocalEvent<MapRemovedEvent>(OnMapRemoved);
        Subs.CVar(_config, Physics3DCVars.Enabled, v => _enabled = v, true);
        Subs.CVar(_config, Physics3DCVars.Gravity, v => _gravity = float.IsFinite(v) ? Math.Clamp(v, -1000, 1000) : 0, true);
        Subs.CVar(_config, Physics3DCVars.Workers, v => _workers = Math.Clamp(v, 1, Math.Min(16, Environment.ProcessorCount)), true);
        Subs.CVar(_config, Physics3DCVars.SlowStep, v => _slowStep = v, true);
    }

    private void OnShutdown(EntityUid uid, Physics3DComponent body, ComponentShutdown args)
        => Detach(uid, body);

    private void OnSliceShutdown(EntityUid uid, DeckSliceComponent slice, ComponentShutdown args)
        => _pvs.SetDeck(uid, null);

    private void OnMapRemoved(MapRemovedEvent args)
    {
        if (_worlds.Remove(args.MapId, out var world))
            world.Dispose();
    }

    private PhysicsWorld3D GetWorld(MapId id)
    {
        if (!_worlds.TryGetValue(id, out var world))
        {
            if (_workers > 1)
                _dispatcher ??= new ThreadDispatcher(_workers);
            world = new PhysicsWorld3D(new Vector3(0, 0, -_gravity), _dispatcher);
            _worlds.Add(id, world);
        }
        return world;
    }

    private void Detach(EntityUid uid, Physics3DComponent body)
    {
        body.World?.Remove(uid);
        body.World = null;
        body.Layout = null;
        _pvs.SetDeck(uid, null);
        if (body.RestoreTraversal && !TerminatingOrDeleted(uid))
            Transform(uid).GridTraversal = true;
        body.RestoreTraversal = false;
        if (body.RestoreCollision && !TerminatingOrDeleted(uid) && TryComp<PhysicsComponent>(uid, out var physics))
            _planar.SetCanCollide(uid, true, body: physics);
        body.RestoreCollision = false;
    }

    private void Stop()
    {
        foreach (var world in _worlds.Values)
            world.Dispose();
        var query = AllEntityQuery<Physics3DComponent>();
        while (query.MoveNext(out var uid, out var body))
            Detach(uid, body);
        var slices = AllEntityQuery<DeckSliceComponent>();
        while (slices.MoveNext(out var uid, out _))
            _pvs.SetDeck(uid, null);
        _worlds.Clear();
        _dispatcher?.Dispose();
        _dispatcher = null;
        _pending.Clear();
        _remaining = 0;
        _running = false;
        LastStepMilliseconds = 0;
    }

    public override void Shutdown()
    {
        if (_running)
            Stop();
        base.Shutdown();
    }

    public override void Update(float frameTime)
    {
        if (!_enabled)
        {
            if (_running)
                Stop();
            return;
        }
        _running = true;
        var start = Stopwatch.GetTimestamp();
        _pending.Clear();
        var query = AllEntityQuery<Physics3DComponent>();
        while (query.MoveNext(out var uid, out var body))
            _pending.Add((uid, body));

        foreach (var (uid, body) in _pending)
        {
            if (body.Deleted || body.Invalid)
                continue;
            var transform = Transform(uid);
            if (body.World != null && (body.WorldId != transform.MapID || !body.World.Contains(uid)))
                Detach(uid, body);
            if (transform.MapID == MapId.Nullspace || _maps.IsPaused(transform.MapID))
                continue;
            if (transform.Anchored || transform.ParentUid != transform.MapUid ||
                HasComp<MapGridComponent>(uid) || HasComp<MapComponent>(uid))
            {
                // Stored items and children of another transform cannot own a world pose.
                if (body.World != null)
                    Detach(uid, body);
                continue;
            }
            try
            {
                Bind(uid, body, transform);
            }
            catch (ArgumentException e)
            {
                Detach(uid, body);
                body.Invalid = true;
                Log.Error($"Invalid 3D body on {uid}: {e.Message}");
            }
        }

        _remaining += float.IsFinite(frameTime) ? Math.Clamp(frameTime, 0f, 8 * StepTime) : 0;
        var steps = (int)(_remaining / StepTime);
        _remaining -= steps * StepTime;
        _empty.Clear();
        foreach (var (map, world) in _worlds)
        {
            if (world.Count == 0)
            {
                _empty.Add(map);
                continue;
            }
            if (_maps.IsPaused(map))
                continue;
            world.SetGravity(new Vector3(0, 0, -_gravity));
            for (var i = 0; i < steps; i++)
                world.Step(StepTime);
            Steps += steps;
        }
        foreach (var map in _empty)
        {
            _worlds[map].Dispose();
            _worlds.Remove(map);
        }

        foreach (var (uid, body) in _pending)
        {
            if (body.Deleted || body.World == null || !body.World.Contains(uid))
                continue;
            Publish(uid, body);
        }
        _pending.Clear();
        var slices = EntityQueryEnumerator<DeckSliceComponent>();
        while (slices.MoveNext(out var uid, out var slice))
        {
            var height = 0f;
            var parent = Transform(uid).ParentUid;
            if (parent.IsValid() && TryComp<Physics3DComponent>(parent, out var hull) && hull.Shape == Shape3D.Hull)
                height = hull.Z;
            _pvs.SetDeck(uid, Math.Clamp(slice.Deck, -4096, 4096) + DeckAt(height));
        }
        LastStepMilliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (_slowStep > 0 && LastStepMilliseconds > _slowStep)
            Log.Warning($"3D physics took {LastStepMilliseconds:F2} ms for {BodyCount} bodies on {WorldCount} maps.");
    }

    private void Bind(EntityUid uid, Physics3DComponent body, TransformComponent transform)
    {
        var xy = transform.LocalPosition;
        var yaw = (float)transform.LocalRotation.Theta;
        var orientation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, yaw);
        if (body.World == null)
        {
            var spec = new BodySpec3D(body.Shape, body.Size, body.Mass, body.GravityScale, body.Rotation,
                body.Fixed, body.Continuous);
            if (body.Shape == Shape3D.Hull)
                body.Layout = new DeckLayout(body.Cells);
            if (body.Rotation == Rotation3D.Free && (body.OrientationW != 0 || body.OrientationXyz != Vector3.Zero))
                orientation = new Quaternion(body.OrientationXyz, body.OrientationW);
            body.WorldId = transform.MapID;
            var world = GetWorld(transform.MapID);
            world.Add(uid, spec, new Motion3D(new Vector3(xy, body.Z), orientation, body.Velocity, body.AngularVelocity), body.Layout);
            body.World = world;
            body.RestoreTraversal = transform.GridTraversal;
            transform.GridTraversal = false;
            body.LastXY = xy;
            body.LastYaw = yaw;
        }
        else if (xy != body.LastXY || yaw != body.LastYaw)
        {
            // External movement (for example an admin teleport) must also move the collider.
            body.World.SetPose(uid, new Vector3(xy, body.Z), orientation);
        }

        // Do not integrate the same body in both solvers.
        if (TryComp<PhysicsComponent>(uid, out var physics) && physics.CanCollide)
        {
            body.RestoreCollision = true;
            _planar.SetCanCollide(uid, false, body: physics);
        }
    }

    private static int DeckAt(float height)
        => (int)Math.Clamp(MathF.Floor((height + 0.001f) / DeckLayout.Height), -1000000, 1000000);

    private void Publish(EntityUid uid, Physics3DComponent body)
    {
        var motion = body.World!.GetMotion(uid);
        var q = motion.Orientation;
        body.Velocity = motion.Velocity;
        body.AngularVelocity = motion.AngularVelocity;
        body.OrientationXyz = new Vector3(q.X, q.Y, q.Z);
        body.OrientationW = q.W;
        body.Z = motion.Position.Z;
        if (body.Shape != Shape3D.Hull)
            _pvs.SetDeck(uid, DeckAt(body.Z));
        var xy = new Vector2(motion.Position.X, motion.Position.Y);
        var yaw = MathF.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.Y * q.Y + q.Z * q.Z));
        var transform = Transform(uid);
        if (transform.NoLocalRotation)
            yaw = 0;
        if (xy != transform.LocalPosition || Math.Abs(yaw - transform.LocalRotation.Theta) > 1e-6)
            _transform.SetLocalPositionRotation(uid, xy, new Angle(yaw), transform);
        body.LastXY = transform.LocalPosition;
        body.LastYaw = (float)transform.LocalRotation.Theta;
    }

    public bool IsActive(EntityUid uid) => TryComp<Physics3DComponent>(uid, out var body) && body.World?.Contains(uid) == true;

    private PhysicsWorld3D RequireWorld(EntityUid uid)
    {
        if (!TryComp<Physics3DComponent>(uid, out var body) || body.World == null || !body.World.Contains(uid))
            throw new InvalidOperationException("The entity has no active 3D body.");
        return body.World;
    }

    public Motion3D GetMotion(EntityUid uid) => RequireWorld(uid).GetMotion(uid);

    /// <summary>Create one server entity with an optional existing visual prototype.</summary>
    public EntityUid SpawnBody(MapId map, BodySpec3D spec, Motion3D motion,
        IEnumerable<DeckCell>? cells = null, string? prototype = null)
    {
        if (!_enabled || !_maps.TryGetMap(map, out var parent) || map == MapId.Nullspace)
            throw new InvalidOperationException("Enable physics3d and choose a valid map.");
        var tiles = cells?.ToList() ?? new List<DeckCell>();
        var layout = spec.Shape == Shape3D.Hull ? new DeckLayout(tiles) : null;
        if (layout is { Count: 0 } || !float.IsFinite(motion.Position.LengthSquared()))
            throw new ArgumentException("Expected a non-empty hull and finite position.");
        var pos = new Vector2(motion.Position.X, motion.Position.Y);
        var uid = SpawnAttachedTo(prototype, new EntityCoordinates(parent.Value, pos));
        try
        {
            var xform = Transform(uid);
            if (xform.Anchored || HasComp<MapGridComponent>(uid) || HasComp<MapComponent>(uid))
                throw new InvalidOperationException("Use an unanchored body prototype.");
            var body = EnsureComp<Physics3DComponent>(uid);
            body.Shape = spec.Shape;
            body.Size = spec.Size;
            body.Mass = spec.Mass;
            body.GravityScale = spec.GravityScale;
            body.Rotation = spec.Rotation;
            body.Fixed = spec.Fixed;
            body.Continuous = spec.Continuous;
            body.Cells = tiles;
            body.Z = motion.Position.Z;
            body.Velocity = motion.Velocity;
            body.AngularVelocity = motion.AngularVelocity;
            var q = motion.Orientation;
            body.OrientationXyz = new Vector3(q.X, q.Y, q.Z);
            body.OrientationW = q.W;
            var yaw = MathF.Atan2(2 * (q.W * q.Z + q.X * q.Y), 1 - 2 * (q.Y * q.Y + q.Z * q.Z));
            if (xform.ParentUid != parent.Value)
                _transform.SetParent(uid, parent.Value);
            _transform.SetLocalPositionRotation(uid, pos, xform.NoLocalRotation ? Angle.Zero : new Angle(yaw), xform);
            _running = true;
            Bind(uid, body, xform);
            Publish(uid, body);
            return uid;
        }
        catch
        {
            Del(uid);
            throw;
        }
    }

    /// <summary>Attach an existing content visual without introducing a second physics body.</summary>
    public EntityUid MountVisual(EntityUid hull, string prototype, Vector2 localPosition, int deck)
    {
        if (!IsActive(hull) || Comp<Physics3DComponent>(hull).Shape != Shape3D.Hull ||
            deck is < -4096 or > 4096 || !float.IsFinite(localPosition.LengthSquared()))
            throw new ArgumentException("Expected an active hull, valid deck and local position.");
        var uid = SpawnAttachedTo(prototype, new EntityCoordinates(hull, localPosition));
        if (HasComp<Physics3DComponent>(uid) || HasComp<PhysicsComponent>(uid))
        {
            Del(uid);
            throw new ArgumentException("Use a visual prototype without a physics component.");
        }
        EnsureComp<DeckSliceComponent>(uid).Deck = deck;
        return uid;
    }

    public void SetViewDeck(EntityUid uid, int? deck)
    {
        if (deck is < -4096 or > 4096 || HasComp<Physics3DComponent>(uid))
            throw new ArgumentException("Only a non-physical observer can select a deck.");
        if (deck.HasValue)
            EnsureComp<DeckSliceComponent>(uid).Deck = deck.Value;
        else
            RemComp<DeckSliceComponent>(uid);
    }
    public float GetMass(EntityUid uid) => RequireWorld(uid).Mass(uid);
    public void Impulse(EntityUid uid, Vector3 impulse, Vector3? point = null)
        => RequireWorld(uid).Impulse(uid, impulse, point);

    public Hit3D? Raycast(MapId map, Vector3 origin, Vector3 direction, float distance, EntityUid? ignore = null)
        => _worlds.TryGetValue(map, out var world) ? world.Raycast(origin, direction, distance, ignore) : null;

    public void Dock(EntityUid a, EntityUid b)
    {
        var world = RequireWorld(a);
        if (world != RequireWorld(b))
            throw new InvalidOperationException("Cannot dock across maps.");
        world.Dock(a, b);
    }

    public bool Undock(EntityUid a, EntityUid b)
    {
        var world = RequireWorld(a);
        return world == RequireWorld(b) && world.Undock(a, b);
    }

    /// <summary>
    /// Separate disconnected sections after a batch of construction edits. All fragments
    /// share the same construction frame initially. Add() converts origin velocity to
    /// each fragment's own centre-of-mass velocity, including the angular contribution.
    /// </summary>
    public IReadOnlyList<EntityUid> SplitHull(EntityUid uid)
    {
        var world = RequireWorld(uid);
        var body = Comp<Physics3DComponent>(uid);
        if (body.Layout == null || world.IsDocked(uid))
            throw new InvalidOperationException("Splitting requires an undocked hull.");
        var parts = body.Layout.ConnectedPieces();
        if (parts.Count <= 1)
            return Array.Empty<EntityUid>();
        if (parts.Count > 256)
            throw new InvalidOperationException("Split would create more than 256 separate hulls.");
        var state = world.GetMotion(uid);
        var spec = new BodySpec3D(Shape3D.Hull, body.Size, body.Mass, body.GravityScale,
            body.Rotation, body.Fixed, body.Continuous);
        var fragments = new List<EntityUid>(parts.Count - 1);
        var newParents = new Dictionary<(int, int, int), EntityUid>();
        try
        {
            for (var i = 1; i < parts.Count; i++)
            {
                var fragment = SpawnBody(body.WorldId, spec, state, parts[i]);
                fragments.Add(fragment);
                foreach (var cell in parts[i])
                    newParents.Add((cell.X, cell.Y, cell.Deck), fragment);
            }
            var retained = new DeckLayout(parts[0]);
            world.RebuildHull(uid, retained);
            body.Layout = retained;
            body.Cells = parts[0];
        }
        catch
        {
            foreach (var fragment in fragments)
                Del(fragment);
            throw;
        }
        foreach (var child in Transform(uid)._children.ToArray())
        {
            if (!TryComp<DeckSliceComponent>(child, out var slice))
                continue;
            var pos = Transform(child).LocalPosition;
            if (newParents.TryGetValue(((int)MathF.Floor(pos.X), (int)MathF.Floor(pos.Y), slice.Deck), out var parent))
                _transform.SetParent(child, parent);
        }
        return fragments;
    }

    /// <summary>Remove disconnected cells in one construction transaction and split at most once.</summary>
    public IReadOnlyList<EntityUid> Breach(EntityUid uid, int x, int y, int bottom, int top, int radius)
    {
        if (radius is < 0 or > 256 || bottom < -4096 || top > 4096 || top < bottom ||
            x is < -100000 or > 100000 || y is < -100000 or > 100000)
            throw new ArgumentOutOfRangeException(nameof(radius));
        var layout = Comp<Physics3DComponent>(uid).Layout ?? throw new InvalidOperationException("Expected a hull.");
        var edits = new List<DeckCell>();
        foreach (var cell in layout.Cells())
        {
            if (cell.Deck < bottom || cell.Deck > top)
                continue;
            var dx = (long)cell.X - x;
            var dy = (long)cell.Y - y;
            if (dx * dx + dy * dy <= radius * radius)
                edits.Add(new DeckCell(cell.X, cell.Y, cell.Deck, DeckTile.Empty));
        }
        return ApplyEdits(uid, edits, true);
    }

    public void EditHull(EntityUid uid, IReadOnlyList<DeckCell> edits)
        => ApplyEdits(uid, edits, false);

    private IReadOnlyList<EntityUid> ApplyEdits(EntityUid uid, IReadOnlyList<DeckCell> edits, bool split)
    {
        var world = RequireWorld(uid);
        var body = Comp<Physics3DComponent>(uid);
        if (body.Layout == null || world.IsDocked(uid))
            throw new InvalidOperationException("Editing requires an undocked hull.");
        try
        {
            var changed = false;
            foreach (var cell in edits)
                changed |= body.Layout.Set(cell);
            if (!changed)
                return Array.Empty<EntityUid>();
            if (body.Layout.Count == 0)
                throw new InvalidOperationException("Delete the hull entity to remove its last tile.");
            if (split)
            {
                var fragments = SplitHull(uid);
                if (fragments.Count != 0)
                    return fragments;
            }
            world.RebuildHull(uid, body.Layout);
            body.Cells = body.Layout.Cells().ToList();
            return Array.Empty<EntityUid>();
        }
        catch
        {
            body.Layout = new DeckLayout(body.Cells);
            throw;
        }
    }

    /// <summary>Import a snapshot of a legacy grid as a floor on a local deck.</summary>
    public List<DeckCell> CaptureDeck(EntityUid gridUid, int deck)
    {
        var grid = Comp<MapGridComponent>(gridUid);
        var cells = new List<DeckCell>();
        foreach (var tile in _maps.GetAllTiles(gridUid, grid))
            cells.Add(new DeckCell(tile.X, tile.Y, deck));
        return cells;
    }
}
