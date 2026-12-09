using System.Text.Json;

namespace AgctorSDK.Core.Utils;

/// <summary>
/// <see cref="JsonElement.TryGetDouble"/> / <see cref="JsonElement.GetInt32"/> throw
/// <see cref="InvalidOperationException"/> when <see cref="JsonValueKind"/> is Null:
/// "requires an element of type 'Number', but the target element has type 'Null'".
/// 3D Director commit reads diagnostics/document numbers (transitionDurationSec, durationSec,
/// startSec/endSec, camera lens/pitch) that specialists serialize as JSON null.
/// </summary>
public static class JsonElementNumbers
{
    public static bool TryDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
            return true;
        value = 0;
        return false;
    }

    public static bool TryInt32(JsonElement el, out int value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        value = 0;
        return false;
    }

    /// <summary>Missing, null, or non-number property → <paramref name="fallback"/>.</summary>
    public static double Read(JsonElement parent, string name, double fallback)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var el))
            return fallback;
        return TryDouble(el, out var d) ? d : fallback;
    }

    public static double? ReadNullable(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var el))
            return null;
        return TryDouble(el, out var d) ? d : null;
    }

    public static int ReadInt(JsonElement parent, string name, int fallback)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var el))
            return fallback;
        return TryInt32(el, out var i) ? i : fallback;
    }
}
