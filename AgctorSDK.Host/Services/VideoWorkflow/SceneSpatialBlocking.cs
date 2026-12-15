using AgctorSDK.Core.SceneMemory;

namespace AgctorSDK.Host.Services.VideoWorkflow;

/// <summary>
/// Stage transforms describe the whole performance. Use them to choose a clear approach
/// to the final mark, without treating them as a per-shot animation track.
/// </summary>
internal static class SceneSpatialBlocking
{
    private const double Clearance = 0.28; // metres from the subject's centre to a solid edge
    private readonly record struct Point(double X, double Z);
    private sealed record Footprint(SceneAnchoredFurniture Item, Point Centre, double HalfX, double HalfZ)
    {
        // Slab intersection against the expanded floor rectangle, including thin dividers.
        public bool Crosses(Point a, Point b)
        {
            double enter = 0, exit = 1;
            bool Clip(double start, double delta, double radius)
            {
                if (Math.Abs(delta) < 1e-8) return Math.Abs(start) <= radius;
                var t0 = (-radius - start) / delta;
                var t1 = (radius - start) / delta;
                enter = Math.Max(enter, Math.Min(t0, t1));
                exit = Math.Min(exit, Math.Max(t0, t1));
                return enter <= exit;
            }
            return Clip(a.X - Centre.X, b.X - a.X, HalfX) && Clip(a.Z - Centre.Z, b.Z - a.Z, HalfZ);
        }

        public static Footprint From(SceneAnchoredFurniture f)
        {
            // A conservative world-aligned envelope for rotated furniture.
            var c = Math.Abs(Math.Cos(f.RotationYRad));
            var s = Math.Abs(Math.Sin(f.RotationYRad));
            return new(f, new(f.Position.X, f.Position.Z),
                (c * f.Scale.X + s * f.Scale.Z) / 2 + Clearance,
                (s * f.Scale.X + c * f.Scale.Z) / 2 + Clearance);
        }
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Z - b.Z, 2));

    public static string? Approach(SceneSetBlueprint? set, SceneEntityShotTransform subject)
    {
        if (set?.AnchoredFurniture is not { Count: > 0 } || subject.StartHolderEntityId != null ||
            subject.EndHolderEntityId != null || subject.StartSurfaceEntityId != null ||
            subject.EndSurfaceEntityId != null || set.AnchoredFurniture.Any(f => f.EntityId == subject.EntityId))
            return null;

        var start = new Point(subject.StartPosition.X, subject.StartPosition.Z);
        var end = new Point(subject.EndPosition.X, subject.EndPosition.Z);
        var furniture = set.AnchoredFurniture.Where(f => f.Scale.X > 0 && f.Scale.Z > 0 && f.Scale.Y > 0.08)
            .Select(Footprint.From).ToArray();
        bool AtSeat(Footprint f, Point p) =>
            f.Item.ArchetypeShape.ToLowerInvariant() is "chair" or "seat" or "stool" or "bench" or "sofa" or "couch"
            && Math.Abs(p.X - f.Centre.X) <= f.HalfX - Clearance + 0.06
            && Math.Abs(p.Z - f.Centre.Z) <= f.HalfZ - Clearance + 0.06;
        var seat = furniture.FirstOrDefault(f => AtSeat(f, end));
        var solids = furniture.Where(f => f != seat && !AtSeat(f, start) &&
            !f.Item.ArchetypeShape.Equals("Doorway", StringComparison.OrdinalIgnoreCase)).ToArray();
        bool Clear(Point a, Point b) => !solids.Any(f => f.Crosses(a, b));
        bool InRoom(Point p) => Math.Abs(p.X) + Clearance <= set.WidthMeters / 2 &&
                                Math.Abs(p.Z) + Clearance <= set.DepthMeters / 2;
        var obstacle = solids.Where(f => f.Crosses(start, end)).MinBy(f => Distance(start, f.Centre));
        // A seat immediately next to a desk still needs an explicit aisle, even when
        // the planned centreline clears it. The rendered opening pose may be off-centre.
        var beside = seat == null ? null : solids.Where(f =>
            Math.Abs(f.Centre.X - end.X) <= f.HalfX + 0.55 && Math.Abs(f.Centre.Z - end.Z) <= f.HalfZ + 0.55)
            .MinBy(f => Distance(f.Centre, end));
        var target = obstacle ?? beside;
        if (target == null) return null;

        var name = subject.Name;
        var obj = target.Item.Name;
        var contact = seat == null ? "" :
            $" Reach {seat.Item.Name} from the open side. For a sit, turn first, plant both feet, then lower onto the seat.";
        if (obstacle == null)
        {
            var side = Math.Abs(end.X - target.Centre.X) > target.HalfX
                ? (end.X > target.Centre.X ? "room-right" : "room-left")
                : (end.Z > target.Centre.Z ? "foreground" : "back-wall");
            return $"{name}: follow the clear aisle at the {side} end of {obj}, on the {seat!.Item.Name} side. " +
                $"If starting in front, step sideways until the entire body clears the outer edge before moving deeper.{contact}";
        }

        // Compare both ends of the obstacle. Accept a detour only when all three
        // legs also clear every other solid and the waypoints fit inside the room.
        var c = target.Centre;
        var x = target.HalfX + 0.06;
        var z = target.HalfZ + 0.06;
        var exits = new (string Side, Point A, Point B)[] {
            ("room-left", new(c.X-x,c.Z-z), new(c.X-x,c.Z+z)),
            ("room-right", new(c.X+x,c.Z-z), new(c.X+x,c.Z+z)),
            ("foreground", new(c.X-x,c.Z+z), new(c.X+x,c.Z+z)),
            ("back-wall", new(c.X-x,c.Z-z), new(c.X+x,c.Z-z))
        };
        string? best = null;
        var shortest = double.PositiveInfinity;
        foreach (var (side, a, b) in exits)
        {
            if (!InRoom(a) || !InRoom(b) || !Clear(a,b)) continue;
            foreach (var (first, last) in new[] { (a,b), (b,a) })
            {
                if (!Clear(start, first) || !Clear(last, end)) continue;
                // Prefer the side the 3D solver used when both routes are clear.
                var cost = Distance(start, first) + Distance(first, last) + Distance(last, end);
                if (subject.MotionPath is { Count: > 2 } path)
                {
                    double Deviation(SceneMotionSample mark) =>
                        Distance(new(mark.Position.X, mark.Position.Z), first) +
                        Distance(new(mark.Position.X, mark.Position.Z), last);
                    cost += path.Min(Deviation);
                }
                if (cost < shortest) (best, shortest) = (side, cost);
            }
        }
        return best == null
            ? $"{name}: stop on the accessible side of {obj} if the path is blocked. Keep solid objects fixed and maintain body clearance."
            : $"{name}: move laterally to the {best} end of {obj}. Clear the corner with the whole body, " +
              $"round the outside edge in view, then turn toward the destination.{contact}";
    }
}
