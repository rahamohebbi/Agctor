using System.Text.Json;

namespace AgctorSDK.Core.Utils;

/// <summary>
/// Number-shaped helpers used by 3D Director commit. Delegates to
/// <see cref="JsonElementValues"/> so string/bool/enum/object reads share the same null guards.
/// </summary>
public static class JsonElementNumbers
{
    public static bool TryDouble(JsonElement el, out double value) => JsonElementValues.TryDouble(el, out value);

    public static bool TryInt32(JsonElement el, out int value) => JsonElementValues.TryInt32(el, out value);

    public static double Read(JsonElement parent, string name, double fallback) =>
        JsonElementValues.Read(parent, name, fallback);

    public static double? ReadNullable(JsonElement parent, string name) =>
        JsonElementValues.ReadNullable(parent, name);

    public static int ReadInt(JsonElement parent, string name, int fallback) =>
        JsonElementValues.ReadInt(parent, name, fallback);
}
