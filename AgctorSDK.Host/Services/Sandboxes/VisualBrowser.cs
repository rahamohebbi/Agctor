using System.Text.Json;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace AgctorSDK.Host.Services.Sandboxes;

public sealed record VisualTarget(string App, string Directory, string Entry, string Route, int Width, int Height)
{
    // Scalar fields preserve value equality across approval serialization. Commas are forbidden in routes.
    public bool Inspect { get; init; }
    public string ExtraRoutes { get; init; } = "";
    public string NewRoutes { get; init; } = "";
    public int Omitted { get; init; }
    public bool Compare { get; init; }
    public bool Fullscreen { get; init; }
    public bool Responsive { get; init; }
    internal string[] Routes => [Route, .. ExtraRoutes.Split(',', StringSplitOptions.RemoveEmptyEntries)];
    internal bool IsNew(string route) => NewRoutes.Split(',').Contains(route);
    internal VisualTarget Alternate() => Width == 390 ? this with { Width = 1280, Height = 800 } : this with { Width = 390, Height = 844 };
}

public sealed record BrowserBox(int X, int Y, int Width, int Height, string Tag, string Key, string? Hook = null,
    bool Overflow = false, bool Toggle = false);
public sealed record BrowserFrame(string Route, string Step, byte[] Jpeg, BrowserBox[] Boxes, bool? Success = null);

internal static class VisualBrowser
{
    internal const int OutputLimit = 8_000_000;
    internal const string ImageName = "mcr.microsoft.com/playwright:v1.66.0-noble";
    internal const string DriverPath = ".agctor-visual.cjs";
    internal static readonly Lazy<string> Driver = new(() =>
    {
        using var reader = new StreamReader(typeof(VisualBrowser).Assembly.GetManifestResourceStream("agctor.visual-browser")!);
        return reader.ReadToEnd();
    });

    internal static string[] Command(VisualTarget target) =>
        ["node", DriverPath, JsonSerializer.Serialize(target, JsonSerializerOptions.Web)];

    internal static string Failure(int code) => code switch
    {
        41 or 127 => "The browser image could not start Node.js or Chromium. Open Visual checks in Overview and verify the browser image.",
        42 => "The app did not serve the requested HTML page. Check its route, runtime and offline dependencies in the sandbox image.",
        43 => "The browser could not capture the requested page. Check for redirects, loading errors or a missing UI.",
        _ => $"Visual sandbox exited with code {code}. Check the image and resource limits in Overview."
    };

    internal static SandboxResult Decode(int code, string output)
    {
        // Never forward application stdout, browser diagnostics or a partial frame into chat.
        const string prefix = "AGCTOR_SCREEN:";
        if (code != 0) return new(code, Failure(code));
        var frame = output.Trim();
        const string gallery = "AGCTOR_GALLERY:";
        if (frame.StartsWith(gallery, StringComparison.Ordinal) && frame.Length <= OutputLimit)
        {
            try
            {
                var frames = JsonSerializer.Deserialize<BrowserFrame[]>(frame.AsSpan(gallery.Length), JsonSerializerOptions.Web);
                if (frames is { Length: > 0 and <= 11 } && frames.All(f => f is { Boxes.Length: <= 160, Jpeg.Length: > 0 and <= 2_097_152 }))
                    return new(0, "") { Frames = frames, Screenshot = frames[0].Jpeg };
            }
            catch (JsonException) { }
            return new(43, Failure(43));
        }
        if (frame.StartsWith(prefix, StringComparison.Ordinal) && frame.Length <= 2_800_020)
        {
            try { return new(0, "") { Screenshot = Convert.FromBase64String(frame[prefix.Length..]) }; }
            catch (FormatException) { }
        }
        return new(43, Failure(43));
    }

    // Guest output is untrusted, including output from custom providers. Decode a
    // bounded, single frame and strip all metadata before displaying or sharing it.
    internal static byte[] Sanitize(byte[]? bytes, VisualTarget target)
    {
        if (bytes is not { Length: > 0 and <= 2 * 1024 * 1024 })
            throw new InvalidDataException("Missing or oversized screenshot.");
        var options = new DecoderOptions { SkipMetadata = true, MaxFrames = 1 };
        if (Image.DetectFormat(bytes).Name is not ("JPEG" or "PNG"))
            throw new InvalidDataException("Unexpected screenshot type.");
        var info = Image.Identify(options, bytes);
        if (info.Width != target.Width || info.Height != target.Height || info.Width > 1920 || info.Height > 1920)
            throw new InvalidDataException("Unexpected screenshot dimensions.");
        using var image = Image.Load<Rgb24>(options, bytes);
        var first = image[0, 0];
        int varied = 0;
        for (int y = 0; y < image.Height && varied < 100; y += 2)
        for (int x = 0; x < image.Width; x += 2)
        {
            var pixel = image[x, y];
            if (Math.Abs(pixel.R - first.R) + Math.Abs(pixel.G - first.G) + Math.Abs(pixel.B - first.B) > 40) varied++;
        }
        if (varied < 100) throw new InvalidDataException("The screenshot appears blank.");
        using var buffer = new MemoryStream();
        image.SaveAsJpeg(buffer, new JpegEncoder { Quality = 88, SkipMetadata = true });
        return buffer.ToArray();
    }
}
