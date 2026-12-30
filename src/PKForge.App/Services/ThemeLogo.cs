using PKForge.Chrome;
using SkiaSharp;

namespace PKForge.App.Services;

/// <summary>
/// The PKForge logo in the current color scheme's colors (Resources/UI/logo/&lt;scheme id&gt;.png),
/// falling back to the app icon when a scheme has none.
/// </summary>
public static class ThemeLogo
{
    public static ImageSource Source() => IconStream.Source(PngAsync);

    /// <summary>The logo's PNG in the current color scheme.</summary>
    public static byte[]? Png() => Png(ColorTheme.Current.Id);

    private static byte[]? Png(string id) =>
        PackageAssetCache.Get($"logo-bytes:{id}", $"ui/logo/{id}.png", static bytes => bytes)
        ?? PackageAssetCache.Get("logo-bytes:fallback", "ui/logo.png", static bytes => bytes);

    private static async Task<byte[]> PngAsync(CancellationToken cancellationToken)
    {
        var id = ColorTheme.Current.Id;
        var png = await PackageAssetCache.GetAsync($"logo-bytes:{id}", $"ui/logo/{id}.png", static bytes => bytes).WaitAsync(cancellationToken).ConfigureAwait(false);
        png ??= await PackageAssetCache.GetAsync("logo-bytes:fallback", "ui/logo.png", static bytes => bytes).WaitAsync(cancellationToken).ConfigureAwait(false);
        return png ?? [];
    }
}
