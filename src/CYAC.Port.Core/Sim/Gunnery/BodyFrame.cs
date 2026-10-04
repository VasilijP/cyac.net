using CYAC.Port.Core.Sim.Session;

namespace CYAC.Port.Core.Sim.Gunnery;

/// <summary>A three-component <c>double</c> vector — the gunnery module's geometric type.</summary>
/// <param name="X">First component (right).</param>
/// <param name="Y">Second component (up).</param>
/// <param name="Z">Third component (forward / north).</param>
/// <remarks>
/// <para>
/// A deliberate twin of <c>CYAC.Port.Render.Vec3</c> (<c>src/CYAC.Port.Render/Geometry.cs</c>):
/// <c>CYAC.Port.Core</c> references no other project, and moving the render
/// type here would change the public surface of every Host file that names <c>Vec3</c>.  The name is
/// distinct (<c>Vec3D</c>) so a Host file importing both namespaces never meets CS0104.  Every
/// operator is written in the SAME expression order as the render type's, so the two produce the
/// same bits; a test proves it on random Euler triples.
/// </para>
/// </remarks>
public readonly record struct Vec3D(double X, double Y, double Z)
{
    /// <summary>The zero vector.</summary>
    public static Vec3D Zero => default;

    /// <summary>Component-wise sum.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static Vec3D operator +(Vec3D left, Vec3D right) =>
        new(left.X + right.X, left.Y + right.Y, left.Z + right.Z);

    /// <summary>Component-wise difference.</summary>
    /// <param name="left">Left operand.</param>
    /// <param name="right">Right operand.</param>
    public static Vec3D operator -(Vec3D left, Vec3D right) =>
        new(left.X - right.X, left.Y - right.Y, left.Z - right.Z);

    /// <summary>Negation.</summary>
    /// <param name="v">The vector.</param>
    public static Vec3D operator -(Vec3D v) => new(-v.X, -v.Y, -v.Z);

    /// <summary>Scales a vector.</summary>
    /// <param name="v">The vector.</param>
    /// <param name="scale">The scale.</param>
    public static Vec3D operator *(Vec3D v, double scale) => new(v.X * scale, v.Y * scale, v.Z * scale);

    /// <summary>Divides a vector by a scalar.</summary>
    /// <param name="v">The vector.</param>
    /// <param name="divisor">The divisor.</param>
    public static Vec3D operator /(Vec3D v, double divisor) => new(v.X / divisor, v.Y / divisor, v.Z / divisor);

    /// <summary>Dot product.</summary>
    /// <param name="other">The other vector.</param>
    public double Dot(Vec3D other) => (X * other.X) + (Y * other.Y) + (Z * other.Z);

    /// <summary>Cross product, right-handed.</summary>
    /// <param name="other">The other vector.</param>
    public Vec3D Cross(Vec3D other) => new(
        (Y * other.Z) - (Z * other.Y),
        (Z * other.X) - (X * other.Z),
        (X * other.Y) - (Y * other.X));

    /// <summary>Euclidean length.</summary>
    public double Length => Math.Sqrt(Dot(this));

    /// <summary>Squared Euclidean length.</summary>
    public double LengthSquared => Dot(this);
}

/// <summary>
/// An orthonormal body frame: the world directions of an object's right, up and forward axes —
/// <b>the renderer's frame, to the bit</b>.
/// </summary>
/// <param name="Right">World direction of local +X — the right wing.</param>
/// <param name="Up">World direction of local +Y.</param>
/// <param name="Forward">World direction of local +Z — the nose.</param>
/// <remarks>
/// <para>
/// A twin of <c>CYAC.Port.Render.Basis3</c> (<c>src/CYAC.Port.Render/Geometry.cs</c>): the same
/// trig, the same products in the same order, so a bullet is tested against the very surface the
/// renderer draws.  The convention, as that file states it from the flight kernel: <b>heading 0 points at +Z and turns toward −X, +Y is up,
/// positive pitch is nose-up, positive roll is right wing DOWN</b>; <c>forward(h, p) = (−sin h ·
/// cos p, sin p, cos h · cos p)</c>.
/// </para>
/// <para>
/// The renderer builds an instance's frame at <c>SceneRenderer.cs</c> (<c>Basis3.FromEuler(
/// instance.HeadingDegrees * Math.PI / 180.0, …)</c>) and places a model vertex at
/// <c>origin + Right·x·scale + Up·y·scale + Forward·z·scale</c>; <see cref="BodyPose"/> carries the
/// same degree → radian product.
/// </para>
/// </remarks>
public readonly record struct BodyFrame(Vec3D Right, Vec3D Up, Vec3D Forward)
{
    /// <summary>The identity frame: right +X, up +Y, forward +Z.</summary>
    public static BodyFrame Identity => new(new Vec3D(1, 0, 0), new Vec3D(0, 1, 0), new Vec3D(0, 0, 1));

    /// <summary>Builds the frame of a heading / pitch / roll triple, in radians — <c>Basis3.FromEuler</c> verbatim.</summary>
    /// <param name="headingRadians">Heading; 0 = +Z, turning toward −X.</param>
    /// <param name="pitchRadians">Pitch; positive = nose up.</param>
    /// <param name="rollRadians">Roll; positive = right wing down.</param>
    public static BodyFrame FromEuler(double headingRadians, double pitchRadians, double rollRadians)
    {
        double ch = Math.Cos(headingRadians), sh = Math.Sin(headingRadians);
        double cp = Math.Cos(pitchRadians), sp = Math.Sin(pitchRadians);
        double cr = Math.Cos(rollRadians), sr = Math.Sin(rollRadians);

        return new BodyFrame(
            Right: new Vec3D((ch * cr) - (sh * sp * sr), -cp * sr, (sh * cr) + (ch * sp * sr)),
            Up: new Vec3D((ch * sr) + (sh * sp * cr), cp * cr, (sh * sr) - (ch * sp * cr)),
            Forward: new Vec3D(-sh * cp, sp, ch * cp));
    }

    /// <summary>Rotates a body-frame vector into world coordinates.</summary>
    /// <param name="local">The body-frame vector.</param>
    public Vec3D ToWorld(Vec3D local) =>
        (Right * local.X) + (Up * local.Y) + (Forward * local.Z);

    /// <summary>Rotates a world vector into this frame — the transpose.</summary>
    /// <param name="world">The world vector.</param>
    public Vec3D ToLocal(Vec3D world) =>
        new(world.Dot(Right), world.Dot(Up), world.Dot(Forward));
}

/// <summary>A victim's pose: its world position and its body frame.</summary>
/// <remarks>
/// <para>
/// The constructors follow the two places the port hands a pool object to the renderer:
/// <c>CombatSceneObjects.Live</c> (<c>MissionSession.cs</c>: position <c>i32 / 256.0</c>; heading
/// <c>(ushort)+0x12 × DegreesPerUnit</c>, pitch <c>(ushort)+0x14 × DegreesPerUnit</c>, roll
/// <c>(ushort)+0x16 × DegreesPerUnit</c>, 2,880 units to the circle) and
/// <c>FlightRasterizer.Scene.cs</c> → <c>SceneRenderer</c> (degrees <c>× Math.PI / 180.0</c> into
/// <c>Basis3.FromEuler</c>).  The words are read UNSIGNED, as there: a word past 2,880 is simply more
/// than a turn, which the trig absorbs (and which the kernel does not produce).
/// </para>
/// </remarks>
public readonly record struct BodyPose
{
    /// <summary>Builds a pose from a position and a frame.</summary>
    /// <param name="position">World position, world units.</param>
    /// <param name="frame">The body frame.</param>
    public BodyPose(Vec3D position, BodyFrame frame)
    {
        Position = position;
        Frame = frame;
    }

    /// <summary>World position, world units (the arena's <c>i32 / 256</c>).</summary>
    public Vec3D Position { get; }

    /// <summary>The body frame.</summary>
    public BodyFrame Frame { get; }

    /// <summary>A pose from degrees — the renderer's <c>SceneInstance</c> fields.</summary>
    /// <param name="position">World position.</param>
    /// <param name="headingDegrees">Heading, degrees.</param>
    /// <param name="pitchDegrees">Pitch, degrees.</param>
    /// <param name="rollDegrees">Roll, degrees.</param>
    public static BodyPose FromDegrees(Vec3D position, double headingDegrees, double pitchDegrees, double rollDegrees) =>
        new(position, BodyFrame.FromEuler(
            headingDegrees * Math.PI / 180.0,
            pitchDegrees * Math.PI / 180.0,
            rollDegrees * Math.PI / 180.0));

    /// <summary>A pose from the three BAM words <c>+0x12/+0x14/+0x16</c> (2,880 to the circle).</summary>
    /// <param name="position">World position.</param>
    /// <param name="heading">The <c>+0x12</c> word.</param>
    /// <param name="pitch">The <c>+0x14</c> word.</param>
    /// <param name="roll">The <c>+0x16</c> word.</param>
    public static BodyPose FromBam(Vec3D position, ushort heading, ushort pitch, ushort roll) =>
        FromDegrees(
            position,
            heading * CombatSceneObjects.DegreesPerUnit,
            pitch * CombatSceneObjects.DegreesPerUnit,
            roll * CombatSceneObjects.DegreesPerUnit);

    /// <summary>A pose straight from a pool object's raw words: position <c>world &lt;&lt; 8</c> plus the three BAM words.</summary>
    /// <param name="x256">Position X, <c>world &lt;&lt; 8</c> (<c>+0x06</c>).</param>
    /// <param name="y256">Position Y (<c>+0x0A</c>).</param>
    /// <param name="z256">Position Z (<c>+0x0E</c>).</param>
    /// <param name="heading">The <c>+0x12</c> word.</param>
    /// <param name="pitch">The <c>+0x14</c> word.</param>
    /// <param name="roll">The <c>+0x16</c> word.</param>
    public static BodyPose FromPool(int x256, int y256, int z256, ushort heading, ushort pitch, ushort roll) =>
        FromBam(new Vec3D(x256 / 256.0, y256 / 256.0, z256 / 256.0), heading, pitch, roll);
}
