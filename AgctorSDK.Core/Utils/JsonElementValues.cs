using System.Globalization;
using System.Text.Json;

namespace AgctorSDK.Core.Utils;

/// <summary>
/// Safe JsonElement reads for Scene Memory commit and compile-response parsing.
/// JsonElement.TryGetDouble / GetBoolean / GetString throw InvalidOperationException
/// when ValueKind is Null or the wrong kind ("requires an element of type 'Number'").
/// Missing, null, or wrong-kind values return the fallback so new fields inherit safety.
/// </summary>
public static class JsonElementValues
{
    public static bool TryDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
            return true;
        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), CultureInfo.InvariantCulture, out value))
            return true;
        value = 0;
        return false;
    }

    public static bool TryInt32(JsonElement el, out int value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value))
            return true;
        if (el.ValueKind == JsonValueKind.String &&
            int.TryParse(el.GetString(), CultureInfo.InvariantCulture, out value))
            return true;
        value = 0;
        return false;
    }

    public static bool TryBool(JsonElement el, out bool value)
    {
        if (el.ValueKind == JsonValueKind.True) { value = true; return true; }
        if (el.ValueKind == JsonValueKind.False) { value = false; return true; }
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out value))
            return true;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n))
        {
            value = n != 0;
            return true;
        }
        value = false;
        return false;
    }

    public static bool TryString(JsonElement el, out string value)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                value = el.GetString() ?? "";
                return true;
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                value = el.ToString();
                return !string.IsNullOrEmpty(value);
            default:
                value = "";
                return false;
        }
    }

    public static bool TryObject(JsonElement parent, string name, out JsonElement obj)
    {
        obj = default;
        if (!TryProperty(parent, name, out var el) || el.ValueKind != JsonValueKind.Object)
            return false;
        obj = el;
        return true;
    }

    public static bool TryArray(JsonElement parent, string name, out JsonElement arr)
    {
        arr = default;
        if (!TryProperty(parent, name, out var el) || el.ValueKind != JsonValueKind.Array)
            return false;
        arr = el;
        return true;
    }

    /// <summary>Does not throw when <paramref name="parent"/> is Null/Array/undefined.</summary>
    public static bool TryProperty(JsonElement parent, string name, out JsonElement value)
    {
        value = default;
        if (parent.ValueKind != JsonValueKind.Object)
            return false;
        return parent.TryGetProperty(name, out value);
    }

    public static double Read(JsonElement parent, string name, double fallback)
    {
        if (!TryProperty(parent, name, out var el))
            return fallback;
        return TryDouble(el, out var d) ? d : fallback;
    }

    public static double? ReadNullable(JsonElement parent, string name)
    {
        if (!TryProperty(parent, name, out var el))
            return null;
        return TryDouble(el, out var d) ? d : null;
    }

    public static int ReadInt(JsonElement parent, string name, int fallback)
    {
        if (!TryProperty(parent, name, out var el))
            return fallback;
        return TryInt32(el, out var i) ? i : fallback;
    }

    public static string ReadString(JsonElement parent, string name, string fallback = "")
    {
        if (!TryProperty(parent, name, out var el))
            return fallback;
        return TryString(el, out var s) && !string.IsNullOrWhiteSpace(s) ? s : fallback;
    }

    public static string? ReadStringOrNull(JsonElement parent, string name)
    {
        if (!TryProperty(parent, name, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        return TryString(el, out var s) ? s : null;
    }

    public static bool ReadBool(JsonElement parent, string name, bool fallback = false)
    {
        if (!TryProperty(parent, name, out var el))
            return fallback;
        return TryBool(el, out var b) ? b : fallback;
    }

    public static TEnum ReadEnum<TEnum>(JsonElement parent, string name, TEnum fallback)
        where TEnum : struct, Enum
    {
        if (!TryProperty(parent, name, out var el))
            return fallback;
        if (el.ValueKind == JsonValueKind.Number && TryInt32(el, out var n) && Enum.IsDefined(typeof(TEnum), n))
            return (TEnum)(object)n;
        if (!TryString(el, out var s) || string.IsNullOrWhiteSpace(s))
            return fallback;
        return Enum.TryParse(s, ignoreCase: true, out TEnum parsed) ? parsed : fallback;
    }
}
