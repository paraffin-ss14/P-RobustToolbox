using System;
using System.Collections.Generic;
using System.Numerics;
using BepuPhysics;
using BepuPhysics.Collidables;
using BepuPhysics.CollisionDetection;
using BepuPhysics.Constraints;
using BepuUtilities;

namespace Robust.Server.Physics3D;

internal sealed class WorldProperties
{
    public float[] GravityScale = new float[64];
    public Vector3 Gravity;
    public readonly HashSet<(int, int)> Docked = new();

    public static (int, int) Key(BodyHandle a, BodyHandle b)
        => a.Value < b.Value ? (a.Value, b.Value) : (b.Value, a.Value);
}

internal struct ContactCallbacks(WorldProperties properties) : INarrowPhaseCallbacks
{
    public void Initialize(Simulation simulation) { }
    public void Dispose() { }

    public bool AllowContactGeneration(int workerIndex, CollidableReference a, CollidableReference b,
        ref float speculativeMargin)
    {
        if (a.Mobility != CollidableMobility.Dynamic && b.Mobility != CollidableMobility.Dynamic)
            return false;
        return properties.Docked.Count == 0 || !properties.Docked.Contains(WorldProperties.Key(a.BodyHandle, b.BodyHandle));
    }

    public bool AllowContactGeneration(int workerIndex, CollidablePair pair, int childIndexA, int childIndexB) => true;

    public bool ConfigureContactManifold<TManifold>(int workerIndex, CollidablePair pair, ref TManifold manifold,
        out PairMaterialProperties material) where TManifold : unmanaged, IContactManifold<TManifold>
    {
        // A soft contact can let a fast projectile cross an entire 15 cm deck.
        material = new PairMaterialProperties(0.7f, 2f, new SpringSettings(240, 1));
        return true;
    }

    public bool ConfigureContactManifold(int workerIndex, CollidablePair pair, int childIndexA,
        int childIndexB, ref ConvexContactManifold manifold) => true;
}

internal struct IntegratorCallbacks(WorldProperties properties) : IPoseIntegratorCallbacks
{
    private Simulation _simulation = null!;
    public AngularIntegrationMode AngularIntegrationMode => AngularIntegrationMode.Nonconserving;
    public bool AllowSubstepsForUnconstrainedBodies => true;
    public bool IntegrateVelocityForKinematics => false;
    public void Initialize(Simulation simulation) => _simulation = simulation;
    public void PrepareForIntegration(float dt) { }

    public void IntegrateVelocity(Vector<int> bodyIndices, Vector3Wide position, QuaternionWide orientation,
        BodyInertiaWide localInertia, Vector<int> integrationMask, int workerIndex, Vector<float> dt,
        ref BodyVelocityWide velocity)
    {
        if (properties.Gravity == Vector3.Zero)
            return;
        Span<float> scales = stackalloc float[Vector<float>.Count];
        ref var active = ref _simulation.Bodies.ActiveSet;
        for (var i = 0; i < scales.Length; i++)
        {
            var index = bodyIndices[i];
            scales[i] = integrationMask[i] != 0 && (uint) index < (uint) active.Count
                ? properties.GravityScale[active.IndexToHandle[index].Value] : 0;
        }
        var factor = dt * new Vector<float>(scales);
        velocity.Linear.X += factor * properties.Gravity.X;
        velocity.Linear.Y += factor * properties.Gravity.Y;
        velocity.Linear.Z += factor * properties.Gravity.Z;
    }
}
