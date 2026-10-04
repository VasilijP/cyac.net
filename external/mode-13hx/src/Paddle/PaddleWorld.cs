using System.Numerics;

namespace mode13hx.Paddle;

public sealed class Ball
{
    public Vector2 Position;
    public Vector2 Velocity;
    public float Radius;
    public uint Color;
}

// The paddle: a capsule (segment of Length along Angle, radius Thickness / 2). Velocity / AngularVelocity are tracked from
// the last MoveTo so a moving paddle can push balls.
public sealed class PaddleBody
{
    public Vector2 Center;
    public float Angle;                 // radians; screen coordinates (+y down), so + turns clockwise
    public float Length;
    public float Thickness = PaddleWorld.DefaultThickness;
    public Vector2 Velocity;
    public float AngularVelocity;

    public Vector2 Direction => new(MathF.Cos(Angle), MathF.Sin(Angle));
    public Vector2 EndA => Center - Direction * (Length / 2f);
    public Vector2 EndB => Center + Direction * (Length / 2f);

    // Velocity of the paddle's surface at a point (linear + rotational).
    public Vector2 VelocityAt(Vector2 point)
    {
        Vector2 r = point - Center;
        return Velocity + new Vector2(-r.Y, r.X) * AngularVelocity;
    }
}

// Pure physics for the paddle demo: walls reflect, the paddle reflects balls about the contact normal and lends them 30 %
// of its surface velocity, speeds stay in [MinSpeed, MaxSpeed]. Fixed 1/240 s sub-steps so nothing tunnels. No drawing,
// no input.
public sealed class PaddleWorld
{
    public const float DefaultThickness = 12f;
    public const float MinSpeed = 120f;
    public const float MaxSpeed = 900f;
    public const float PaddleTransfer = 0.3f;
    public const double FixedStep = 1.0 / 240.0;
    private const double MaxBacklog = 0.25;

    private readonly Random random;
    private double backlog;

    public PaddleWorld(float width, float height, int seed = 1)
    {
        Width = width;
        Height = height;
        random = new Random(seed);
        Paddle = new PaddleBody { Center = new Vector2(width / 2f, height * 0.75f), Length = width / 8f };
    }

    public float Width { get; }
    public float Height { get; }
    public PaddleBody Paddle { get; }
    public List<Ball> Balls { get; } = [];

    // Place the paddle (clamped inside the world) and derive its velocity from the move over dt seconds.
    public void MovePaddle(Vector2 center, float angle, double dt)
    {
        center = Vector2.Clamp(center, Vector2.Zero, new Vector2(Width, Height));
        if (dt > 0)
        {
            Paddle.Velocity = (center - Paddle.Center) / (float)dt;
            Paddle.AngularVelocity = (angle - Paddle.Angle) / (float)dt;
        }
        Paddle.Center = center;
        Paddle.Angle = angle;
    }

    public void Step(double dt)
    {
        backlog = Math.Min(backlog + Math.Max(0, dt), MaxBacklog);
        while (backlog >= FixedStep)
        {
            backlog -= FixedStep;
            foreach (Ball ball in Balls) SubStep(ball, (float)FixedStep);
        }
    }

    private void SubStep(Ball ball, float dt)
    {
        ClampSpeed(ball);
        ball.Position += ball.Velocity * dt;
        Walls(ball);
        Collide(ball);
        ClampSpeed(ball);
        Walls(ball);
    }

    private void Walls(Ball ball)
    {
        float r = ball.Radius;
        if (ball.Position.X - r < 0) { ball.Position.X = r; ball.Velocity.X = MathF.Abs(ball.Velocity.X); }
        if (ball.Position.X + r > Width) { ball.Position.X = Width - r; ball.Velocity.X = -MathF.Abs(ball.Velocity.X); }
        if (ball.Position.Y - r < 0) { ball.Position.Y = r; ball.Velocity.Y = MathF.Abs(ball.Velocity.Y); }
        if (ball.Position.Y + r > Height) { ball.Position.Y = Height - r; ball.Velocity.Y = -MathF.Abs(ball.Velocity.Y); }
    }

    public static Vector2 ClosestOnSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 <= 1e-9f) return a;
        float t = Math.Clamp(Vector2.Dot(p - a, ab) / len2, 0f, 1f);
        return a + ab * t;
    }

    private void Collide(Ball ball)
    {
        PaddleBody p = Paddle;
        float half = p.Thickness / 2f;
        Vector2 q = ClosestOnSegment(ball.Position, p.EndA, p.EndB);
        Vector2 d = ball.Position - q;
        float dist = d.Length();
        float reach = ball.Radius + half;
        if (dist >= reach) return;

        Vector2 n;
        if (dist > 1e-4f) n = d / dist;
        else
        {
            // Centre exactly on the segment: push out against the relative motion.
            Vector2 side = new(-p.Direction.Y, p.Direction.X);
            n = Vector2.Dot(ball.Velocity - p.VelocityAt(q), side) > 0 ? -side : side;
        }

        Vector2 surface = p.VelocityAt(q);
        Vector2 relative = ball.Velocity - surface;
        if (Vector2.Dot(relative, n) < 0)
        {
            Vector2 v = ball.Velocity;
            float vn = Vector2.Dot(v, n);
            if (vn < 0) v -= 2f * vn * n;       // reflect about the contact normal
            ball.Velocity = v + PaddleTransfer * surface;
        }
        ball.Position = q + n * (reach + 0.01f);
    }

    private static void ClampSpeed(Ball ball)
    {
        float speed = ball.Velocity.Length();
        if (speed < 1e-4f) { ball.Velocity = new Vector2(MinSpeed, 0); return; }
        if (speed < MinSpeed) ball.Velocity *= MinSpeed / speed;
        else if (speed > MaxSpeed) ball.Velocity *= MaxSpeed / speed;
    }

    // A ball of the given colour at a random spot clear of the paddle, heading in a random direction.
    public Ball Spawn(uint color)
    {
        Ball ball = new() { Radius = 8 + random.Next(7), Color = color };
        float clearance = ball.Radius + Paddle.Thickness / 2f + 40f;
        Vector2 position = new(Width / 2f, ball.Radius + 1f);
        for (int attempt = 0; attempt < 64; attempt++)
        {
            Vector2 candidate = new(ball.Radius + (float)random.NextDouble() * Math.Max(0f, Width - 2 * ball.Radius),
                                    ball.Radius + (float)random.NextDouble() * Math.Max(0f, Height - 2 * ball.Radius));
            position = candidate;
            if (Vector2.Distance(candidate, ClosestOnSegment(candidate, Paddle.EndA, Paddle.EndB)) >= clearance) break;
        }
        double angle = random.NextDouble() * 2 * Math.PI;
        float speed = 200f + (float)random.NextDouble() * 200f;
        ball.Position = position;
        ball.Velocity = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * speed;
        Balls.Add(ball);
        return ball;
    }

    public void Clear() => Balls.Clear();
}
