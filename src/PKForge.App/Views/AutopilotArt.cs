using PKForge.App.Services;
using PKForge.Chrome;
using SkiaSharp;

namespace PKForge.App.Views;

/// <summary>
/// Canvas-side game art for the Living Dex Autopilot: the bundled cartridge icon of a game
/// (the same <see cref="GameArt.GetIconAsync(string)"/> lookup, with its pair fallback, the Home shelf uses),
/// decoded once as a bitmap, and the PKSM pixel icons the plan rows speak with.
/// </summary>
public static class AutopilotArt
{
    private static readonly Dictionary<string, SKBitmap?> Games = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, SKBitmap?> Heroes = new(StringComparer.Ordinal);
    private static readonly HashSet<string> Loading = new(StringComparer.Ordinal);
    private static readonly List<Action> Waiters = [];
    private static readonly object Gate = new();

    // Icons are tinted with theme colors (PksmIcons): a new theme starts a new icon cache.
    static AutopilotArt()
    {
        ArtMemory.OnTrim(Gate, static () => { lock (Gate) { Games.Clear(); Heroes.Clear(); } });
    }

    /// <summary>The decoded icon for a game's art label; null while loading (then <paramref name="ready"/> runs) or when none is bundled.</summary>
    public static SKBitmap? Game(string? artLabel, Action? ready) => Load(Games, "icon:", artLabel, GameArt.GetIconAsync, ready);

    /// <summary>A save's cartridge icon: the player's own art (its card &gt; Look), else its game's bundled icon.</summary>
    public static SKBitmap? Save(PKForge.Domain.DetectedSave save, Action? ready) =>
        GameArt.CustomPath(save.CustomArtKey, PKForge.Domain.GameArtKind.Cartridge) is { } own
            ? Load(Games, "own:", own, path => Task.FromResult<string?>(path), ready)
            : Game(save.ArtLabel, ready);

    /// <summary>A game's wide picture (its bundled hero art); null while loading (then <paramref name="ready"/> runs) or when none is bundled.</summary>
    public static SKBitmap? Hero(string? artLabel, Action? ready) => Load(Heroes, "hero:", artLabel, GameArt.GetHeroAsync, ready);

    /// <summary>A save's wide picture: the player's own, else its game's bundled one.</summary>
    public static SKBitmap? HeroOf(PKForge.Domain.DetectedSave save, Action? ready) =>
        GameArt.GetHero(save) is { } own ? Load(Heroes, "own-hero:", own, path => Task.FromResult<string?>(path), ready) : Hero(save.ArtLabel, ready);

    private static SKBitmap? Load(Dictionary<string, SKBitmap?> cache, string kind, string? artLabel, Func<string, Task<string?>> find, Action? ready)
    {
        if (string.IsNullOrWhiteSpace(artLabel)) return null;
        lock (Gate)
        {
            if (cache.TryGetValue(artLabel, out var bitmap)) return bitmap;
            if (ready is not null) Waiters.Add(ready);
            if (!Loading.Add(kind + artLabel)) return null;
        }
        _ = Task.Run(async () =>
        {
            SKBitmap? decoded = null;
            try
            {
                if (await find(artLabel).ConfigureAwait(false) is { } path)
                {
                    var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
                    decoded = await AssetDecodeGate.RunAsync(() => SKBitmap.Decode(bytes)).ConfigureAwait(false);
                }
                // Its image then shares the pixels instead of copying them.
                decoded?.SetImmutable();
            }
            catch
            {
                // No art: the caller draws its stand-in.
            }
            List<Action> waiters;
            lock (Gate)
            {
                cache[artLabel] = decoded;
                Loading.Remove(kind + artLabel);
                waiters = [.. Waiters];
                Waiters.Clear();
            }
            MainThread.BeginInvokeOnMainThread(() => { foreach (var w in waiters) w(); });
        });
        return null;
    }

    /// <summary>A PKSM pixel icon, tinted, as a bitmap; package reads and decoding happen off the UI thread.</summary>
    public static SKBitmap? Icon(string name, string tint = PksmIcons.White) => PksmIcons.Bitmap(name, tint);

    public static void DrawIcon(SKCanvas c, string name, SKRect r, string tint = PksmIcons.White, byte alpha = 0xFF)
    {
        if (Icon(name, tint) is not { } bitmap) return;
        // Proportions kept and whole pixel steps: an icon is never squeezed into the square it is given.
        var image = SpriteImages.Of(bitmap);
        var dest = PixelFit.Rect(image, r);
        using var paint = new SKPaint { Color = SKColors.White.WithAlpha(alpha) };
        c.DrawImage(image, dest, PixelFit.Sampling(image, dest), paint);
    }
}
