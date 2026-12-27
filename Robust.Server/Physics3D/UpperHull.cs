using System;
using System.Collections.Generic;
using System.Numerics;

namespace Robust.Server.Physics3D;

/// <summary>Upper deck volumes projected onto their exterior SS14 grid's yaw and position.
/// The regular two-dimensional solver owns all contacts between base grids.</summary>
public sealed class UpperHull
{
    private readonly List<HullBox> _boxes = new();
    public float Radius { get; private set; }
    public float Mass { get; private set; }
    public int Count => _boxes.Count;

    public void Rebuild(PhysicsWorld3D.DeckTerrain terrain)
    {
        terrain.CopyUpperBoxes(_boxes);
        Radius = Mass = 0;
        foreach (var b in _boxes)
        {
            var ext = Vector3.Abs(b.Center) + b.Size * .5f;
            Radius = Math.Max(Radius, new Vector2(ext.X, ext.Y).Length());
            Mass += b.Mass;
        }
    }

    public readonly record struct Pose(Vector2 Origin, float Yaw, Vector2 Velocity, float Angular, Vector2 Center);
    public readonly record struct Hit(Vector2 Normal, Vector2 Point, float Time, float Depth, int Level);
    private readonly record struct Axes(Vector2 X, Vector2 Y)
    {
        public static Axes From(float yaw)
        {
            var (sin, cos) = MathF.SinCos(yaw);
            return new(new(cos, sin), new(-sin, cos));
        }

        public float Width(HullBox b, Vector2 axis) =>
            .5f * (MathF.Abs(Vector2.Dot(X, axis)) * b.Size.X + MathF.Abs(Vector2.Dot(Y, axis)) * b.Size.Y);

        public Vector2 Locate(HullBox b, Vector2 origin) => origin + X * b.Center.X + Y * b.Center.Y;
    }

    public static Vector2 VelocityAt(Pose pose, Vector2 world)
    {
        var offset = world - pose.Center;
        return pose.Velocity + new Vector2(-offset.Y, offset.X) * pose.Angular;
    }

    // Swept separating axes for yaw-only boxes. Test the Z interval first. Rotation
    // is linearized at each box centre over this single server step.
    public static bool Contact(UpperHull a, Pose pa, UpperHull b, Pose pb, float dt, out Hit hit)
    {
        hit = default;
        if (a.Count == 0 || b.Count == 0 || !float.IsFinite(dt) || dt < 0)
            return false;
        var reach = a.Radius + b.Radius +
            (VelocityAt(pa, pa.Origin) - VelocityAt(pb, pb.Origin)).Length() * dt;
        if (Vector2.DistanceSquared(pa.Origin, pb.Origin) > reach * reach)
            return false;

        var ra = Axes.From(pa.Yaw);
        var rb = Axes.From(pb.Yaw);
        ReadOnlySpan<Vector2> axes = [ra.X, ra.Y, rb.X, rb.Y];
        var found = false;
        foreach (var x in a._boxes)
        {
            var cx = ra.Locate(x, pa.Origin);
            var vx = VelocityAt(pa, cx);
            foreach (var y in b._boxes)
            {
                if (Math.Abs(x.Center.Z - y.Center.Z) + .0001f >= (x.Size.Z + y.Size.Z) * .5f)
                    continue;
                var cy = rb.Locate(y, pb.Origin);
                var vy = VelocityAt(pb, cy);
                var delta = cy - cx;
                var relative = vy - vx;
                var enter = float.NegativeInfinity;
                var leave = dt;
                var depth = float.PositiveInfinity;
                var normal = Vector2.Zero;
                var overlapAxis = Vector2.Zero;
                foreach (var axis in axes)
                {
                    var r = ra.Width(x, axis) + rb.Width(y, axis);
                    var d = Vector2.Dot(delta, axis);
                    var v = Vector2.Dot(relative, axis);
                    var overlap = r - MathF.Abs(d);
                    if (overlap < depth)
                    {
                        depth = overlap;
                        overlapAxis = d < 0 ? -axis : axis;
                    }
                    if (MathF.Abs(v) < 1e-6f)
                    {
                        if (overlap < 0) { leave = -1; break; }
                        continue;
                    }
                    var near = (-r - d) / v;
                    var far = (r - d) / v;
                    if (near > far)
                        (near, far) = (far, near);
                    if (near > enter)
                    {
                        enter = near;
                        normal = v > 0 ? -axis : axis;
                    }
                    leave = Math.Min(leave, far);
                    if (leave < enter)
                        break;
                }
                if (leave < 0 || enter > leave)
                    continue;
                var time = Math.Max(0, enter);
                if (enter < 0)
                    normal = overlapAxis;
                if (found && (time > hit.Time || time == hit.Time && depth <= hit.Depth))
                    continue;

                var ax = cx + vx * time;
                var by = cy + vy * time;
                var tangent = new Vector2(-normal.Y, normal.X);
                var tx = Vector2.Dot(ax, tangent);
                var ty = Vector2.Dot(by, tangent);
                var wx = ra.Width(x, tangent);
                var wy = rb.Width(y, tangent);
                var along = .5f * (Math.Max(tx - wx, ty - wy) + Math.Min(tx + wx, ty + wy));
                var distance = .5f * (Vector2.Dot(ax + by, normal) + ra.Width(x, normal) - rb.Width(y, normal));
                var point = distance * normal + along * tangent;
                if (Vector2.Dot(VelocityAt(pb, point) - VelocityAt(pa, point), normal) >= -.0001f)
                    continue;
                var level = (int)MathF.Round((x.Center.Z - x.Size.Z * .5f + DeckLayout.Thickness) / DeckLayout.Height);
                hit = new Hit(normal, point, time, Math.Max(0, depth), level);
                found = true;
            }
        }
        return found;
    }
}
