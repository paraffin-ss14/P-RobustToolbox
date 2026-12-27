using System;
using System.Collections.Generic;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.Constraints;
using BepuPhysics.Trees;
using BepuUtilities;
using BepuUtilities.Memory;
using Robust.Shared.GameObjects;

namespace Robust.Server.Physics3D;

public enum Shape3D : byte { Box, Sphere, Capsule, Hull }
public enum Rotation3D : byte { Free, Yaw, Locked }

public readonly record struct BodySpec3D(Shape3D Shape, Vector3 Size, float Mass = 1,
    float GravityScale = 1, Rotation3D Rotation = Rotation3D.Free, bool Fixed = false, bool Continuous = false);

/// <summary>Position and linear velocity refer to the construction origin, not the centre of mass.</summary>
public readonly record struct Motion3D(Vector3 Position, Quaternion Orientation,
    Vector3 Velocity = default, Vector3 AngularVelocity = default);

public readonly record struct Hit3D(EntityUid Entity, Vector3 Position, Vector3 Normal, float Distance);

/// <summary>One isolated solver per map. Mutations are made by the game thread between steps.</summary>
public sealed partial class PhysicsWorld3D : IDisposable
{
    private readonly BufferPool _pool = new();
    private readonly WorldProperties _properties = new();
    private readonly Simulation _sim;
    private readonly Dictionary<EntityUid, Entry> _bodies = new();
    private readonly Dictionary<BodyHandle, EntityUid> _owners = new();
    private readonly List<BodyHandle> _nearby = new();
    private readonly Dictionary<(int, int), (ConstraintHandle First, ConstraintHandle Second)> _docks = new();
    private readonly IThreadDispatcher? _dispatcher;
    private bool _disposed;

    private readonly record struct Entry(BodyHandle Handle, TypedIndex Shape, Vector3 Center,
        float Mass, BodySpec3D Spec, int BoxCount, int Refits);

    public int Count => _bodies.Count;
    public int ActiveCount => _sim.Bodies.ActiveSet.Count;
    public int DockCount => _docks.Count;
    public bool Contains(EntityUid uid) => _bodies.ContainsKey(uid);
    public float Mass(EntityUid uid) => _bodies[uid].Mass;
    public int ShapeCount(EntityUid uid) => _bodies[uid].BoxCount;
    public bool Awake(EntityUid uid) => _sim.Bodies[_bodies[uid].Handle].Awake;
    public bool IsDocked(EntityUid uid) => IsDocked(_bodies[uid].Handle);
    public Vector3 CenterOfMass(EntityUid uid) => _sim.Bodies[_bodies[uid].Handle].Pose.Position;

    public PhysicsWorld3D(Vector3 gravity) : this(gravity, null) { }

    internal PhysicsWorld3D(Vector3 gravity, IThreadDispatcher? dispatcher)
    {
        ValidateVector(gravity);
        _dispatcher = dispatcher;
        _properties.Gravity = gravity;
        _sim = Simulation.Create(_pool, new ContactCallbacks(_properties), new IntegratorCallbacks(_properties),
            new SolveDescription(8, 1));
        _sim.Deterministic = true;
    }

    private static void ValidateVector(Vector3 v)
    {
        if (!float.IsFinite(v.LengthSquared()))
            throw new ArgumentOutOfRangeException(nameof(v));
    }

    public void SetGravity(Vector3 gravity)
    {
        ValidateVector(gravity);
        if (_properties.Gravity == gravity)
            return;
        _properties.Gravity = gravity;
        foreach (var entry in _bodies.Values)
        {
            if (entry.Spec.Fixed || entry.Spec.GravityScale == 0)
                continue;
            var body = _sim.Bodies[entry.Handle];
            body.Awake = true;
        }
    }

    public void Step(float seconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!float.IsFinite(seconds) || seconds <= 0 || seconds > 0.1f)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        if (Count > 0)
            _sim.Timestep(seconds, ActiveCount >= 256 ? _dispatcher : null);
    }

    public Motion3D GetMotion(EntityUid uid)
    {
        var entry = _bodies[uid];
        var body = _sim.Bodies[entry.Handle];
        var offset = Vector3.Transform(entry.Center, body.Pose.Orientation);
        return new Motion3D(body.Pose.Position - offset, body.Pose.Orientation,
            body.Velocity.Linear - Vector3.Cross(body.Velocity.Angular, offset), body.Velocity.Angular);
    }

    public void SetPose(EntityUid uid, Vector3 position, Quaternion orientation)
    {
        ValidateVector(position);
        if (!float.IsFinite(orientation.LengthSquared()) || orientation.LengthSquared() < 1e-8f)
            throw new ArgumentOutOfRangeException(nameof(orientation));
        var entry = _bodies[uid];
        var body = _sim.Bodies[entry.Handle];
        WakeNeighbours(body.BoundingBox);
        orientation = Quaternion.Normalize(orientation);
        body.Awake = true;
        body.Pose = new RigidPose(position + Vector3.Transform(entry.Center, orientation), orientation);
        body.UpdateBounds();
        WakeNeighbours(body.BoundingBox);
    }

    public void Impulse(EntityUid uid, Vector3 impulse, Vector3? worldPoint = null)
    {
        ValidateVector(impulse);
        var body = _sim.Bodies[_bodies[uid].Handle];
        if (body.Kinematic)
            throw new InvalidOperationException("A fixed body cannot receive an impulse.");
        var offset = worldPoint.GetValueOrDefault(body.Pose.Position) - body.Pose.Position;
        ValidateVector(offset);
        body.Awake = true;
        body.ApplyImpulse(impulse, offset);
    }

    public void Add(EntityUid uid, BodySpec3D spec, Motion3D motion, DeckLayout? hull = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_bodies.ContainsKey(uid) || _terrain?.Owner == uid || !uid.IsValid())
            throw new ArgumentException("Expected a unique, valid entity.", nameof(uid));
        ValidateVector(motion.Position);
        ValidateVector(motion.Velocity);
        ValidateVector(motion.AngularVelocity);
        var length = motion.Orientation.LengthSquared();
        if (!float.IsFinite(length) || length < 1e-8f || !float.IsFinite(spec.GravityScale) ||
            spec.Rotation > Rotation3D.Locked || !float.IsFinite(spec.Mass) || spec.Mass <= 0)
            throw new ArgumentOutOfRangeException(nameof(spec));
        var orientation = Quaternion.Normalize(motion.Orientation);
        var previousRefits = HullRefits;
        var shape = MakeShape(spec, hull, out var inertia, out var center, out var count);
        var mass = 1 / inertia.InverseMass;
        var angular = motion.AngularVelocity;
        if (spec.Rotation == Rotation3D.Locked)
        {
            inertia.InverseInertiaTensor = default;
            angular = Vector3.Zero;
        }
        else if (spec.Rotation == Rotation3D.Yaw)
        {
            Symmetric3x3.Invert(inertia.InverseInertiaTensor, out var tensor);
            inertia.InverseInertiaTensor = new Symmetric3x3 { ZZ = 1 / tensor.ZZ };
            angular = new Vector3(0, 0, angular.Z);
        }

        var offset = Vector3.Transform(center, orientation);
        var pose = new RigidPose(motion.Position + offset, orientation);
        var velocity = new BodyVelocity(motion.Velocity + Vector3.Cross(angular, offset), angular);
        var collider = new CollidableDescription(shape, spec.Continuous
            ? ContinuousDetection.Continuous(1e-4f, 1e-4f) : ContinuousDetection.Passive);
        var desc = spec.Fixed
            ? BodyDescription.CreateKinematic(pose, collider, new BodyActivityDescription(0.01f))
            : BodyDescription.CreateDynamic(pose, velocity, inertia, collider, new BodyActivityDescription(0.01f));
        var handle = _sim.Bodies.Add(desc);
        if (handle.Value >= _properties.GravityScale.Length)
            Array.Resize(ref _properties.GravityScale, (handle.Value + 1) * 2);
        _properties.GravityScale[handle.Value] = spec.GravityScale;
        _bodies.Add(uid, new Entry(handle, shape, center, mass, spec, count, previousRefits == HullRefits ? 0 : _recycledAge));
        _owners.Add(handle, uid);
    }

    private TypedIndex MakeShape(BodySpec3D spec, DeckLayout? layout, out BodyInertia inertia,
        out Vector3 center, out int count)
    {
        center = default;
        count = 1;
        var size = spec.Size;
        if (spec.Shape != Shape3D.Hull)
        {
            ValidateVector(size);
            if (size.X < 0.001f || size.Y < 0.001f || size.Z < 0.001f)
                throw new ArgumentOutOfRangeException(nameof(spec));
        }
        switch (spec.Shape)
        {
            case Shape3D.Box:
                var box = new Box(size.X, size.Y, size.Z);
                inertia = box.ComputeInertia(spec.Mass);
                return _sim.Shapes.Add(box);
            case Shape3D.Sphere:
                var sphere = new Sphere(size.X / 2);
                inertia = sphere.ComputeInertia(spec.Mass);
                return _sim.Shapes.Add(sphere);
            case Shape3D.Capsule when size.Z >= size.X:
            case Shape3D.Hull when layout is { Count: > 0 }:
                break;
            default:
                throw new ArgumentException("Invalid body shape, empty hull or capsule shorter than its diameter.");
        }

        var builder = new CompoundBuilder(_pool, _sim.Shapes, 8);
        try
        {
            if (spec.Shape == Shape3D.Capsule)
            {
                var capsule = new Capsule(size.X / 2, size.Z - size.X);
                builder.Add(capsule, new RigidPose(Vector3.Zero,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2)), spec.Mass);
            }
            else
            {
                foreach (var part in layout!.GetBoxes())
                    builder.Add(new Box(part.Size.X, part.Size.Y, part.Size.Z),
                        new RigidPose(part.Center), part.Mass);
            }
            builder.BuildDynamicCompound(out var children, out inertia, out center);
            count = children.Length;
            return count > 16
                ? BuildLargeHull(children)
                : _sim.Shapes.Add(new Compound(children));
        }
        finally
        {
            builder.Dispose();
        }
    }

    // A rebuild can reuse the previous spatial hierarchy. The old body is removed
    // before editing the tree, so no collision pair can retain a stale child index.
    private Tree? _recycledTree;
    private int _recycledAge;
    public long HullRefits { get; private set; }

    private TypedIndex BuildLargeHull(Buffer<CompoundChild> children)
    {
        if (_recycledTree is not { } tree ||
            Math.Abs(children.Length - tree.LeafCount) > tree.LeafCount / 8)
            return _sim.Shapes.Add(new BigCompound(children, _sim.Shapes, _pool));

        // The centre of mass may shift even when just one tile changes.
        // Refresh every leaf, retaining the hierarchy instead of sorting it again.
        _recycledTree = null;
        while (tree.LeafCount > children.Length)
            tree.RemoveAt(tree.LeafCount - 1);
        for (var i = 0; i < children.Length; i++)
        {
            ref var child = ref children[i];
            ref var box = ref _sim.Shapes.GetShape<Box>(child.ShapeIndex.Index);
            var extent = new Vector3(box.HalfWidth, box.HalfHeight, box.HalfLength);
            var position = child.LocalPose.Position;
            if (i < tree.LeafCount)
                tree.UpdateBounds(i, position - extent, position + extent);
            else
            {
                var bounds = new BepuUtilities.BoundingBox(position - extent, position + extent);
                tree.Add(ref bounds, _pool);
            }
        }
        tree.Refit();
        HullRefits++;
        return _sim.Shapes.Add(new BigCompound { Children = children, Tree = tree });
    }

    private void RecycleHull(Entry entry)
    {
        var old = _sim.Shapes.GetShape<BigCompound>(entry.Shape.Index);
        _sim.Shapes.Remove(entry.Shape);
        // Hull children are unique boxes allocated by CompoundBuilder.
        for (var i = 0; i < old.Children.Length; i++)
            _sim.Shapes.Remove(old.Children[i].ShapeIndex);
        _pool.Return(ref old.Children);
        _recycledTree = old.Tree;
        _recycledAge = entry.Refits + 1;
    }

    public void RebuildHull(EntityUid uid, DeckLayout layout)
    {
        var entry = _bodies[uid];
        if (entry.Spec.Shape != Shape3D.Hull || layout.Count == 0)
            throw new InvalidOperationException("Expected a non-empty hull.");
        if (IsDocked(entry.Handle))
            throw new InvalidOperationException("Undock before changing hull geometry.");
        var motion = GetMotion(uid);
        // Periodic full builds bound tree degradation after repeated cuts.
        RemoveCore(uid, entry.BoxCount >= 128 && entry.Refits < 15);
        try
        {
            Add(uid, entry.Spec, motion, layout);
        }
        finally
        {
            if (_recycledTree is { } unused)
            {
                unused.Dispose(_pool);
                _recycledTree = null;
            }
        }
        WakeNeighbours(_sim.Bodies[_bodies[uid].Handle].BoundingBox);
    }

    private struct NeighbourQuery(List<BodyHandle> results) : IBreakableForEach<CollidableReference>
    {
        public bool LoopBody(CollidableReference candidate)
        {
            if (candidate.Mobility == CollidableMobility.Dynamic)
                results.Add(candidate.BodyHandle);
            return true;
        }
    }

    private void WakeNeighbours(BepuUtilities.BoundingBox bounds)
    {
        // A sleeping object can lose its support when a floor disappears.
        // Finish the query before waking anything since waking modifies the trees.
        if (_sim.Bodies.ActiveSet.Count == _bodies.Count)
            return;
        _nearby.Clear();
        var query = new NeighbourQuery(_nearby);
        var margin = new Vector3(0.05f);
        _sim.BroadPhase.GetOverlaps(bounds.Min - margin, bounds.Max + margin, ref query);
        foreach (var handle in _nearby)
        {
            var body = _sim.Bodies[handle];
            if (!body.Awake)
                body.Awake = true;
        }
    }

    private bool IsDocked(BodyHandle handle)
    {
        foreach (var (a, b) in _docks.Keys)
        {
            if (a == handle.Value || b == handle.Value)
                return true;
        }
        return false;
    }

    // Two distinct anchors constrain yaw as well as translation. This avoids
    // imposing an angular constraint along already locked pitch/roll axes.
    public void Dock(EntityUid first, EntityUid second)
    {
        var a = _bodies[first];
        var b = _bodies[second];
        var key = WorldProperties.Key(a.Handle, b.Handle);
        if (first == second || a.Spec.Shape != Shape3D.Hull || b.Spec.Shape != Shape3D.Hull ||
            a.Spec.Rotation != Rotation3D.Yaw || b.Spec.Rotation != Rotation3D.Yaw ||
            a.Spec.Fixed && b.Spec.Fixed || _docks.ContainsKey(key))
            throw new InvalidOperationException("Expected two undocked yaw-only hulls, at least one dynamic.");
        var bodyA = _sim.Bodies[a.Handle];
        var bodyB = _sim.Bodies[b.Handle];
        var midpoint = (bodyA.Pose.Position + bodyB.Pose.Position) * 0.5f;
        ConstraintHandle Anchor(Vector3 point)
        {
            return _sim.Solver.Add(a.Handle, b.Handle, new BallSocket
            {
                LocalOffsetA = Vector3.Transform(point - bodyA.Pose.Position, Quaternion.Conjugate(bodyA.Pose.Orientation)),
                LocalOffsetB = Vector3.Transform(point - bodyB.Pose.Position, Quaternion.Conjugate(bodyB.Pose.Orientation)),
                SpringSettings = new SpringSettings(40, 1)
            });
        }
        var joints = (Anchor(midpoint - Vector3.UnitX), Anchor(midpoint + Vector3.UnitX));
        _docks.Add(key, joints);
        _properties.Docked.Add(key);
    }

    public bool Undock(EntityUid first, EntityUid second)
        => Undock(WorldProperties.Key(_bodies[first].Handle, _bodies[second].Handle));

    private bool Undock((int, int) key)
    {
        if (!_docks.Remove(key, out var joints))
            return false;
        _sim.Solver.Remove(joints.First);
        _sim.Solver.Remove(joints.Second);
        _properties.Docked.Remove(key);
        return true;
    }

    public bool Remove(EntityUid uid) => RemoveCore(uid, false);

    private bool RemoveCore(EntityUid uid, bool recycle)
    {
        if (!_bodies.TryGetValue(uid, out var entry))
            return false;
        if (!_disposed)
            WakeNeighbours(_sim.Bodies[entry.Handle].BoundingBox);
        _bodies.Remove(uid);
        if (_docks.Count > 0)
        {
            foreach (var key in _docks.Keys)
            {
                if (key.Item1 == entry.Handle.Value || key.Item2 == entry.Handle.Value)
                    Undock(key);
            }
        }
        _owners.Remove(entry.Handle);
        _sim.Bodies.Remove(entry.Handle);
        if (recycle)
            RecycleHull(entry);
        else
            _sim.Shapes.RecursivelyRemoveAndDispose(entry.Shape, _pool);
        return true;
    }

    public Hit3D? Raycast(Vector3 origin, Vector3 direction, float distance, EntityUid? ignore = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ValidateVector(origin);
        ValidateVector(direction);
        if (direction.LengthSquared() < 1e-10f || !float.IsFinite(distance) || distance <= 0)
            throw new ArgumentOutOfRangeException(nameof(distance));
        var handler = new RayHandler(_owners, _terrain?.Owner, ignore);
        _sim.RayCast(origin, Vector3.Normalize(direction), distance, ref handler);
        return handler.Hit;
    }

    private struct RayHandler(Dictionary<BodyHandle, EntityUid> owners, EntityUid? terrain, EntityUid? ignore) : IRayHitHandler
    {
        public Hit3D? Hit;
        private EntityUid Owner(CollidableReference c) =>
            c.Mobility == CollidableMobility.Static ? terrain!.Value : owners[c.BodyHandle];
        public bool AllowTest(CollidableReference c) => Owner(c) != ignore;
        public bool AllowTest(CollidableReference c, int childIndex) => true;
        public void OnRayHit(in RayData ray, ref float maximumT, float t, in Vector3 normal,
            CollidableReference c, int childIndex)
        {
            maximumT = t;
            Hit = new Hit3D(Owner(c), ray.Origin + t * ray.Direction, normal, t);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        foreach (var uid in _bodies.Keys)
            Remove(uid);
        _terrain?.Clear();
        _sim.Dispose();
        _pool.Clear();
        _disposed = true;
    }
}
