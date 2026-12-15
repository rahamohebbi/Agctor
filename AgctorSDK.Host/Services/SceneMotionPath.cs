using System.Text.Json;
using AgctorSDK.Core.SceneMemory;
using AgctorSDK.Core.Utils;

namespace AgctorSDK.Host.Services;

internal static class SceneMotionPath
{
    public static IReadOnlyList<SceneMotionSample>? Read(JsonElement entity)
    {
        if (!JsonElementValues.TryArray(entity, "motionPath", out var samples) ||
            samples.GetArrayLength() is < 2 or > 61) return null;
        List<SceneMotionSample> result = [];
        foreach (var sample in samples.EnumerateArray())
        {
            if (sample.ValueKind != JsonValueKind.Object ||
                !JsonElementValues.TryObject(sample, "position", out var p) ||
                JsonElementValues.ReadNullable(sample, "timeSec") is not double t ||
                JsonElementValues.ReadNullable(p, "x") is not double x ||
                JsonElementValues.ReadNullable(p, "y") is not double y ||
                JsonElementValues.ReadNullable(p, "z") is not double z ||
                !double.IsFinite(t) || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z) ||
                t < 0 || (result.Count > 0 && t <= result[^1].TimeSec)) return null;
            result.Add(new(t, new(x, y, z)));
        }
        return result;
    }

    public static SceneEntityShotTransform Slice(SceneEntityShotTransform actor, double start, double end)
    {
        if (actor.MotionPath is not { Count: >= 2 } path || start >= end) return actor;
        SceneVec3 At(double time)
        {
            if (time <= path[0].TimeSec) return path[0].Position;
            for (int i = 1; i < path.Count; i++)
            {
                if (path[i].TimeSec < time) continue;
                var a = path[i - 1];
                var b = path[i];
                var u = (time - a.TimeSec) / (b.TimeSec - a.TimeSec);
                double Mix(double first, double last) => first + (last - first) * u;
                return new(Mix(a.Position.X, b.Position.X), Mix(a.Position.Y, b.Position.Y), Mix(a.Position.Z, b.Position.Z));
            }
            return path[^1].Position;
        }
        var from = At(start);
        var to = At(end);
        return actor with {
            StartPosition = from, EndPosition = to,
            MotionPath = [new(start, from), .. path.Where(p => p.TimeSec > start && p.TimeSec < end), new(end, to)]
        };
    }
}
