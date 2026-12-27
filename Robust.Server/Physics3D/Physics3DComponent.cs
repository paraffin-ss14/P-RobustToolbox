using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Serialization.Manager.Attributes;

namespace Robust.Server.Physics3D;

/// <summary>
/// Server-owned body. X, Y and yaw are the projection in the existing TransformComponent.
/// Supply size as full extents, sphere/capsule diameter in X, capsule total height in Z.
/// </summary>
[RegisterComponent]
public sealed partial class Physics3DComponent : Component
{
    [DataField] public Shape3D Shape = Shape3D.Box;
    [DataField] public Vector3 Size = Vector3.One;
    [DataField] public float Mass = 1;
    [DataField] public float GravityScale = 1;
    [DataField] public Rotation3D Rotation = Rotation3D.Yaw;
    [DataField] public bool Fixed;
    [DataField] public bool Continuous;
    [DataField] public float Z;
    [DataField] public Vector3 Velocity;
    [DataField] public Vector3 AngularVelocity;
    [DataField] public List<DeckCell> Cells = new();
    // In free rotation mode the planar projection alone cannot recover tilt on reload.
    [DataField] internal Vector3 OrientationXyz;
    [DataField] internal float OrientationW;
    internal PhysicsWorld3D? World;
    internal DeckLayout? Layout;
    internal MapId WorldId;
    internal bool RestoreCollision;
    internal bool RestoreTraversal;
    internal bool Invalid;
    internal Vector2 LastXY;
    internal float LastYaw;
}

/// <summary>Assign a visual, existing character or camera to a deck without adding another rigid body.</summary>
[RegisterComponent]
public sealed partial class DeckSliceComponent : Component
{
    [DataField] public int Deck;
}
