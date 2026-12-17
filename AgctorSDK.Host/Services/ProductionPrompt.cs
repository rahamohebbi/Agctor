namespace AgctorSDK.Host.Services;

/// <summary>Whole-film scripts have a separate budget from individual Scene Memory shots.</summary>
internal static class ProductionPrompt
{
    public const int MaxLength = 32_000;

    public static void CheckLength(string? prompt)
    {
        if (prompt?.Length > MaxLength)
            throw new ArgumentException(FormattableString.Invariant(
                $"The script has {prompt.Length:N0} characters. Shorten it to {MaxLength:N0} or fewer."));
    }
}
