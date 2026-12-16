using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;

namespace AgctorSDK.Host.Services.Coding;

internal static class CodingPhotos
{
    // The browser scales and re-encodes uploads first. Validate the actual bytes for API callers too.
    internal static void Validate(byte[][] photos)
    {
        if (photos.Length > 4) throw new ArgumentException("Attach up to four photos per message.");
        var options = new DecoderOptions { SkipMetadata = true, MaxFrames = 1 };
        foreach (var bytes in photos)
        {
            if (bytes is not { Length: > 0 and <= 2 * 1024 * 1024 })
                throw new ArgumentException("Each prepared photo must be at most 2 MB.");
            try
            {
                if (Image.DetectFormat(bytes).Name is not ("JPEG" or "PNG"))
                    throw new ArgumentException("Prepared photos must be JPEG or PNG.");
                var info = Image.Identify(options, bytes);
                if (info.Width > 1920 || info.Height > 1920)
                    throw new ArgumentException("Prepared photos must be at most 1920 pixels per side.");
                using var decoded = Image.Load(options, bytes);
            }
            catch (Exception e) when (e is ImageFormatException or NotSupportedException or InvalidDataException)
            {
                throw new ArgumentException("Could not read this photo. Choose a valid JPEG or PNG.", e);
            }
        }
    }
}
