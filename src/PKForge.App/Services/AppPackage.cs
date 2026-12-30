using PKForge.Infrastructure;

namespace PKForge.App.Services;

/// <summary>Bundled assets that Android, Skia or a picker must open by local path.</summary>
internal static class AppPackage
{
    private static readonly SemaphoreSlim AsyncPathGate = new(Math.Clamp(Environment.ProcessorCount / 4, 1, 2));
    private static readonly Lazy<PackageFiles> Files = new(() => new PackageFiles(FileSystem.CacheDirectory, Install(),
        "NDS12.ttf", "MPLUSRounded1c-Regular.ttf", "menu-sounds", "gym-badge.m4a", "evolution.m4a"));

    /// <summary>The asset as a file. Reads storage: not for a paint.</summary>
    /// <param name="again">Copies it once more: the copy could not be read.</param>
    public static string PathOf(string asset, bool again = false) =>
        Files.Value.Get(Path.GetFileName(asset), () => FileSystem.OpenAppPackageFileAsync(asset).GetAwaiter().GetResult(), again);

    /// <summary>Copies a package asset to a path without blocking the caller.</summary>
    public static async Task<string> PathOfAsync(string asset, bool again = false)
    {
        await AsyncPathGate.WaitAsync().ConfigureAwait(false);
        try { return await Task.Run(() => PathOf(asset, again)).ConfigureAwait(false); }
        finally { AsyncPathGate.Release(); }
    }

    // When the app was last installed rather than its version: a build can be installed over one of the same number.
    private static string Install()
    {
        try { return LastInstalled().ToString(System.Globalization.CultureInfo.InvariantCulture); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Warn("start", $"The install time could not be read: {error.Message}");
            return "0";
        }
    }

    private static long LastInstalled()
    {
        var context = Platform.AppContext;
        return context.PackageManager!.GetPackageInfo(context.PackageName!, 0)?.LastUpdateTime ?? 0;
    }
}
