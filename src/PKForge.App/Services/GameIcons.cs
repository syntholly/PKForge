using PKForge.Domain;
using SkiaSharp;

namespace PKForge.App.Services;

/// <summary>The games' own pictures, small enough for a list's rows and read once.</summary>
public static class GameIcons
{
    private const int Side = 128;
    private const int MaxCachedImages = 256;
    private const long MaxCachedPixelBytes = 8L * 1024 * 1024;
    private static readonly Dictionary<string, SKImage> Made = [];
    private static readonly Queue<string> Eviction = [];
    private static long _cachedPixelBytes;

    static GameIcons() => ArtMemory.OnTrim(typeof(GameIcons), static () =>
    {
        lock (Made)
        {
            Made.Clear();
            Eviction.Clear();
            _cachedPixelBytes = 0;
        }
    });

    /// <summary>A save's picture: the player's own, else its game's; null when there is none.</summary>
    public static async Task<SKImage?> OfAsync(DetectedSave? save) => save is null ? null : await ReadAsync(await GameArt.GetIconAsync(save));

    public static async Task<SKImage?> OfAsync(string? game) => game is null ? null : await ReadAsync(await GameArt.GetIconAsync(game));

    /// <summary>One picture a save, in their order.</summary>
    public static Task<SKImage?[]> OfAllAsync(IEnumerable<DetectedSave?> saves) => Task.WhenAll(saves.Select(OfAsync));

    public static Task<SKImage?[]> OfAllAsync(IEnumerable<string?> games) => Task.WhenAll(games.Select(OfAsync));

    private static async Task<SKImage?> ReadAsync(string? path)
    {
        if (path is null) return null;
        lock (Made)
            if (Made.TryGetValue(path, out var known)) return known;
        SKImage? image;
        try
        {
            var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            image = await AssetDecodeGate.RunAsync(() => Read(bytes)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            image = null;
        }
        if (image is null) return null;
        lock (Made)
        {
            // Two rows of one game read it at the same time: they share the first.
            if (Made.TryAdd(path, image))
            {
                Eviction.Enqueue(path);
                _cachedPixelBytes += (long)image.Width * image.Height * 4;
                while ((Made.Count > MaxCachedImages || _cachedPixelBytes > MaxCachedPixelBytes) && Eviction.TryDequeue(out var oldest))
                    if (Made.Remove(oldest, out var removed)) _cachedPixelBytes -= (long)removed.Width * removed.Height * 4;
                return image;
            }
            image.Dispose();
            return Made[path];
        }
    }

    private static SKImage? Read(byte[] bytes)
    {
        try
        {
            using var small = AssetDecodeGate.DecodeScaled(bytes, Side);
            return small is null ? null : SKImage.FromBitmap(small);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // the row does without
        }
    }
}
