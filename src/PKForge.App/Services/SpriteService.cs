using PKForge.Domain;
using SkiaSharp;

namespace PKForge.App.Services;

/// <summary>Loads and caches bundled PKHeX sprite assets as Skia bitmaps. Fully offline; no CDN dependency.</summary>
public interface ISpriteService
{
    /// <summary>
    /// Bundled pixel sprite (PKHeX art) for the exact look, resolved by
    /// <see cref="SpriteCatalog.BundledCandidates"/>; null while a background load is pending.
    /// </summary>
    SKBitmap? GetSprite(SpriteLook look);

    /// <summary>Warms the cache for a look and invokes <paramref name="onLoaded"/> when ready; never for a look already known to have no picture.</summary>
    void Warm(SpriteLook look, Action onLoaded);

    /// <summary>Plain species / form / shiny look - for surfaces that genuinely know no more (dex grids).</summary>
    SKBitmap? GetSprite(int species, int form, bool shiny) => GetSprite(new SpriteLook(species, form, shiny));

    /// <inheritdoc cref="Warm(SpriteLook, Action)"/>
    void Warm(int species, int form, bool shiny, Action onLoaded) => Warm(new SpriteLook(species, form, shiny), onLoaded);

    /// <summary>Ball icon by PKHeX ball id; null while loading / unknown ball.</summary>
    SKBitmap? GetBall(int ball);

    /// <summary>Warms the ball-icon cache and invokes <paramref name="onLoaded"/> when ready.</summary>
    void WarmBall(int ball, Action onLoaded);

    /// <summary>
    /// BDSP-style box icon (the optional add-on) in three states:
    /// false while it loads (draw nothing, no pixel flash);
    /// true with the icon; true with null when the add-on has none (draw the pixel sprite).
    /// </summary>
    bool TryGetBdspIcon(SpriteLook look, Action onLoaded, out SKBitmap? icon);

    /// <summary>
    /// Showdown's static front sprite (bundled with the app), trimmed to its opaque pixels, with
    /// the same three states as <see cref="TryGetBdspIcon"/>: false while it loads; true with the
    /// sprite; true with null when Showdown has none for this look (draw PKHeX's art).
    /// </summary>
    bool TryGetShowdownFront(SpriteLook look, Action onLoaded, out SKBitmap? sprite);

    /// <summary>
    /// The look as <paramref name="game"/> drew it (PokeAPI's version sprites, downloaded once and
    /// kept on the device), trimmed to its opaque pixels. Three states as <see cref="TryGetBdspIcon"/>:
    /// false while it loads; true with the sprite; true with null when that game has none for this
    /// look, or it could not be fetched (offline: asked again a minute later).
    /// </summary>
    bool TryGetVersionSprite(VersionSprites.Game game, SpriteLook look, Action onLoaded, out SKBitmap? sprite)
    {
        sprite = null;
        return true;
    }

    /// <summary>
    /// The PKHeX shiny sprite for a shiny look, trimmed to its visible pixels, only when real
    /// shiny art exists (never the normal sprite in its place). Three states as
    /// <see cref="TryGetBdspIcon"/>: false while it loads; true with the sprite; true with null
    /// when there is no shiny art (draw the normal icon with the shiny star).
    /// </summary>
    bool TryGetShinySprite(SpriteLook look, Action onLoaded, out SKBitmap? sprite);

    /// <summary>
    /// Showdown's box icon for a look, as the bundled icon sheet plus the icon's cell on it,
    /// with the same three states: false while the sheet loads; true with the sheet and cell;
    /// true with a null sheet when Showdown has no icon for this look.
    /// </summary>
    bool TryGetShowdownIcon(SpriteLook look, Action onLoaded, out SKBitmap? sheet, out SKRectI cell);

    /// <summary>Forgets which looks had no add-on icon, after an add-on was downloaded.</summary>
    void ForgetAddOnLookups();
}

public sealed class SpriteService : ISpriteService
{
    private const int MaxCacheEntries = 1024;
    private const long MaxCachePixelBytes = 32L * 1024 * 1024;
    private const int MaxSpriteSide = 256;
    private readonly Dictionary<string, SKBitmap?> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AssetDecodePriority> _decodePriorities = new(StringComparer.Ordinal);
    private long _cachedPixelBytes;
    // A page and a window over it may wait for the same picture: each is told.
    private readonly Dictionary<string, List<Action>> _waiting = new(StringComparer.Ordinal);

    /// <summary>Under the gate: whoever asks is told once the picture is there. True for the first one, who loads it.</summary>
    private bool Asks(string key, Action onLoaded, AssetDecodePriority priority)
    {
        if (!_decodePriorities.TryGetValue(key, out var queued) || (int)priority < (int)queued) _decodePriorities[key] = priority;
        if (!_waiting.TryGetValue(key, out var waiting)) _waiting[key] = waiting = [];
        if (waiting.Count < 64 && !waiting.Contains(onLoaded)) waiting.Add(onLoaded);
        return _loading.Add(key);
    }

    private static AssetDecodePriority CallerPriority => FrameInvalidator.Painting is null
        ? AssetDecodePriority.Interactive
        : AssetDecodePriority.Visible;

    private AssetDecodePriority PriorityOf(string key)
    {
        lock (_gate) return _decodePriorities.GetValueOrDefault(key, AssetDecodePriority.Interactive);
    }

    private Task<T> DecodeAsync<T>(string key, Func<T> decode) =>
        AssetDecodeGate.RunWithPriorityAsync(decode, () => PriorityOf(key));

    private void Tell(string key)
    {
        List<Action>? waiting;
        lock (_gate)
        {
            _decodePriorities.Remove(key);
            if (!_waiting.Remove(key, out waiting)) return;
        }
        foreach (var told in waiting) told();
    }
    private readonly Queue<string> _eviction = new();
    private readonly Lock _gate = new();

    // Screen artwork decoders share AssetDecodeGate; this gate only bounds network requests.
    private static readonly SemaphoreSlim NetworkGate = new(4);

    /// <summary>Sprite decodes still in flight (diagnostics: a box is "settled" when none are).</summary>
    internal int PendingLoads
    {
        get { lock (_gate) return _loading.Count; }
    }

    public SKBitmap? GetSprite(SpriteLook look)
    {
        lock (_gate)
            return _cache.GetValueOrDefault(look.CacheKey);
    }

    /// <summary>The first two generations never wrote the ball down: it is told as a Poké Ball, and drawn as one.</summary>
    private static int BallShown(int ball) => ball == 0 ? 4 : ball;

    public SKBitmap? GetBall(int ball)
    {
        ball = BallShown(ball);
        lock (_gate)
            return _cache.GetValueOrDefault($"ball-{ball}");
    }

    public void WarmBall(int ball, Action onLoaded)
    {
        ball = BallShown(ball);
        var key = $"ball-{ball}";
        var priority = CallerPriority;
        var ready = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var known))
            {
                // There is no such picture: asking for another paint would never end.
                if (known is null) return;
                ready = true;
            }
            else if (!Asks(key, onLoaded, priority)) return;
        }
        if (ready) { onLoaded(); return; }

        Task.Run(async () =>
        {
            SKBitmap? bitmap = null;
            try
            {
                var bytes = await ReadPackageAssetAsync($"balls/_ball{ball}.png").ConfigureAwait(false);
                bitmap = await DecodeAsync(key, () => SKBitmap.Decode(bytes)).ConfigureAwait(false);
            }
            catch
            {
                // Unknown ball id: cache the null so we don't retry forever.
            }
            lock (_gate)
            {
                _loading.Remove(key);
                bitmap?.SetImmutable();
                Store(key, bitmap);
            }
            Tell(key);
        });
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public void Warm(SpriteLook look, Action onLoaded)
    {
        var key = look.CacheKey;
        var priority = CallerPriority;
        var ready = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var known))
            {
                // There is no such picture: asking for another paint would never end.
                if (known is null) return;
                ready = true;
            }
            else if (!Asks(key, onLoaded, priority)) return;
        }
        if (ready) { onLoaded(); return; }

        Task.Run(async () =>
        {
            var bitmap = await LoadWithFallbackAsync(look, key).ConfigureAwait(false);
            lock (_gate)
            {
                _loading.Remove(key);
                // Read-only from here on: whatever draws it shares its pixels instead of keeping a copy.
                bitmap?.SetImmutable();
                Store(key, bitmap);
            }
            Tell(key);
        });
    }

    /// <summary>Stores a bitmap and trims count and pixel memory. Caller holds <see cref="_gate"/>.</summary>
    private void Store(string key, SKBitmap? bitmap)
    {
        if (_cache.TryGetValue(key, out var old)) _cachedPixelBytes -= PixelBytes(old);
        _cache[key] = bitmap;
        _cachedPixelBytes += PixelBytes(bitmap);
        _eviction.Enqueue(key);
        TrimCache(key);
    }

    /// <summary>Drops old cached images, but leaves active pages' bitmap references alive.</summary>
    private void TrimCache(string keepKey)
    {
        var skipped = 0;
        while ((_cache.Count > MaxCacheEntries || _cachedPixelBytes > MaxCachePixelBytes) && _eviction.TryDequeue(out var oldest))
        {
            if (oldest == keepKey)
            {
                _eviction.Enqueue(oldest);
                if (++skipped >= _eviction.Count) break;
                continue;
            }
            if (_cache.Remove(oldest, out var removed))
            {
                _cachedPixelBytes -= PixelBytes(removed);
                skipped = 0;
            }
        }
    }

    private static long PixelBytes(SKBitmap? bitmap) => bitmap is null ? 0
        : Math.Min((long)bitmap.RowBytes * bitmap.Height, MaxCachePixelBytes + 1);

    public SpriteService() => ArtMemory.OnTrim(this, () =>
    {
        lock (_gate)
        {
            _cache.Clear();
            _eviction.Clear();
            _cachedPixelBytes = 0;
        }
    });

    // Which add-on file a look resolves to (null: none), found once per look: a box repaints
    // every frame while it animates, and probing the disk each time would be wasteful.
    private readonly Dictionary<string, string?> _bdspPaths = new(StringComparer.Ordinal);

    // Repaints of boxes that drew a pixel sprite for want of an add-on icon, so an add-on
    // arriving in the background shows up without leaving the box.
    private readonly Dictionary<string, Action> _awaitingAddOn = new(StringComparer.Ordinal);

    public void ForgetAddOnLookups()
    {
        Action[] repaint;
        lock (_gate)
        {
            _bdspPaths.Clear();
            repaint = [.. _awaitingAddOn.Values.Distinct()];
            _awaitingAddOn.Clear();
        }
        foreach (var invalidate in repaint) MainThread.BeginInvokeOnMainThread(invalidate);
    }

    private readonly Dictionary<string, DateTime> _versionRetryAfter = new(StringComparer.Ordinal);
    private const string VersionsBase = "https://raw.githubusercontent.com/PokeAPI/sprites/master/sprites/pokemon/versions/";

    public bool TryGetVersionSprite(VersionSprites.Game game, SpriteLook look, Action onLoaded, out SKBitmap? sprite)
    {
        sprite = null;
        var (path, cacheName) = VersionSprites.File(game, look);
        var key = "ver-" + cacheName;
        var priority = CallerPriority;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out sprite)) return true;
            if (_versionRetryAfter.TryGetValue(key, out var after) && DateTime.UtcNow < after) return true;
            if (!Asks(key, onLoaded, priority)) return false;
        }

        Task.Run(async () =>
        {
            SKBitmap? bitmap = null;
            var known = true;
            var diskPath = Path.Combine(FileSystem.AppDataDirectory, "versions", cacheName);
            // A game that never drew this look is remembered on the device, so it is asked once.
            var none = diskPath + ".none";
            try
            {
                if (!File.Exists(none))
                {
                    await NetworkGate.WaitAsync().ConfigureAwait(false);
                    try { await DownloadToDiskAsync(VersionsBase + path, diskPath, CancellationToken.None).ConfigureAwait(false); }
                    finally { NetworkGate.Release(); }
                    var bytes = await File.ReadAllBytesAsync(diskPath).ConfigureAwait(false);
                    bitmap = await DecodeAsync(key, () =>
                    {
                        using var decoded = SKBitmap.Decode(bytes);
                        return decoded is null ? null : TrimToOpaque(decoded);
                    }).ConfigureAwait(false);
                }
            }
            catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                try { Directory.CreateDirectory(Path.GetDirectoryName(none)!); File.WriteAllBytes(none, []); } catch (IOException) { }
            }
            catch (Exception error) when (error is HttpRequestException or IOException or TaskCanceledException)
            {
                known = false;
            }
            lock (_gate)
            {
                _loading.Remove(key);
                if (known)
                {
                    bitmap?.SetImmutable();
                    Store(key, bitmap);
                }
                else _versionRetryAfter[key] = DateTime.UtcNow.AddMinutes(1);
            }
            Tell(key);
        });
        return false;
    }

    public bool TryGetShowdownFront(SpriteLook look, Action onLoaded, out SKBitmap? sprite)
    {
        sprite = null;
        if (ShowdownCatalog.FrontPath(look) is not { } path) return true;
        var key = "sdfront-" + path;
        var priority = CallerPriority;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out sprite)) return true;
            if (!Asks(key, onLoaded, priority)) return false;
        }

        Task.Run(async () =>
        {
            SKBitmap? bitmap = null;
            try
            {
                var bytes = await ReadPackageAssetAsync(path).ConfigureAwait(false);
                bitmap = await DecodeAsync(key, () =>
                {
                    using var decoded = SKBitmap.Decode(bytes);
                    return decoded is null ? null : TrimToOpaque(decoded);
                }).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or FileNotFoundException) { }
            lock (_gate)
            {
                _loading.Remove(key);
                bitmap?.SetImmutable();
                Store(key, bitmap); // a missing file caches null: PKHeX's art from then on
            }
            Tell(key);
        });
        return false;
    }

    /// <summary>
    /// A copy cropped to the opaque pixels. Showdown's fronts sit in 96×96 frames with uneven
    /// padding; trimmed, every sprite can stand on the same ground line.
    /// </summary>
    private static SKBitmap TrimToOpaque(SKBitmap source, byte threshold = 0)
    {
        var bounds = PKForge.Chrome.StoragePaint.OpaqueBounds(source, new SKRectI(0, 0, source.Width, source.Height), threshold);
        if (bounds.IsEmpty) return source.Copy();
        using var trimmed = new SKBitmap();
        source.ExtractSubset(trimmed, bounds);
        return trimmed.Copy();
    }

    public bool TryGetShinySprite(SpriteLook look, Action onLoaded, out SKBitmap? sprite)
    {
        sprite = null;
        if (!look.Shiny) return true;
        var key = "shiny-" + look.CacheKey;
        var priority = CallerPriority;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out sprite)) return true;
            if (!Asks(key, onLoaded, priority)) return false;
        }

        Task.Run(async () =>
        {
            SKBitmap? bitmap = null;
            try
            {
                // Only candidates that keep the shiny colours; the first bundled one wins.
                // PKHeX's pixel art stops before the newest ones: Showdown's shiny front covers most of those.
                var paths = SpriteCatalog.BundledCandidates(look)
                    .Where(c => c.Fidelity is SpriteFidelity.Exact or SpriteFidelity.GenderMissing).Select(c => c.Path);
                if (ShowdownCatalog.FrontPath(look) is { } front) paths = paths.Append(front);
                foreach (var path in paths)
                {
                    byte[] bytes;
                    try
                    {
                        bytes = await ReadPackageAssetAsync(path).ConfigureAwait(false);
                    }
                    catch (FileNotFoundException) { continue; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { break; }
                    bitmap = await DecodeAsync(key, () =>
                    {
                        using var decoded = SKBitmap.Decode(bytes);
                        // Faint edge pixels (alpha 16 and under) would skew the fit to the icon.
                        return decoded is null ? null : TrimToOpaque(decoded, 16);
                    }).ConfigureAwait(false);
                    break;
                }
            }
            catch (IOException) { }
            lock (_gate)
            {
                _loading.Remove(key);
                bitmap?.SetImmutable();
                Store(key, bitmap);
            }
            Tell(key);
        });
        return false;
    }

    // The icon sheet is shared by every box icon, so it is loaded once and never evicted.
    private SKBitmap? _iconSheet;
    private bool _iconSheetLoading, _iconSheetMissing;
    private AssetDecodePriority _iconSheetPriority = AssetDecodePriority.Interactive;
    private readonly List<Action> _iconSheetWaiters = [];

    public bool TryGetShowdownIcon(SpriteLook look, Action onLoaded, out SKBitmap? sheet, out SKRectI cell)
    {
        sheet = null;
        cell = default;
        if (ShowdownCatalog.IconCell(look) is not { } found) return true;
        cell = new SKRectI(found.X, found.Y, found.X + found.Width, found.Y + found.Height);
        var priority = CallerPriority;
        lock (_gate)
        {
            if (_iconSheet is not null) { sheet = _iconSheet; return true; }
            if (_iconSheetMissing) return true;
            if (_iconSheetWaiters.Count < 512) _iconSheetWaiters.Add(onLoaded);
            if ((int)priority < (int)_iconSheetPriority) _iconSheetPriority = priority;
            if (_iconSheetLoading) return false;
            _iconSheetLoading = true;
        }

        Task.Run(async () =>
        {
            SKBitmap? bitmap = null;
            try
            {
                var bytes = await ReadPackageAssetAsync(ShowdownCatalog.IconSheetPath).ConfigureAwait(false);
                bitmap = await AssetDecodeGate.RunWithPriorityAsync(() => SKBitmap.Decode(bytes), () =>
                {
                    lock (_gate) return _iconSheetPriority;
                }).ConfigureAwait(false);
                // Read-only from here on: whatever draws from the sheet shares its pixels
                // instead of copying all eight megabytes of it.
                bitmap?.SetImmutable();
            }
            catch (Exception error) when (error is IOException or FileNotFoundException) { }
            Action[] waiting;
            lock (_gate)
            {
                _iconSheet = bitmap;
                _iconSheetMissing = bitmap is null; // unreadable: PKHeX's icons from then on
                _iconSheetLoading = false;
                waiting = [.. _iconSheetWaiters.Distinct()];
                _iconSheetWaiters.Clear();
            }
            foreach (var invalidate in waiting) invalidate();
        });
        return false;
    }

    public bool TryGetBdspIcon(SpriteLook look, Action onLoaded, out SKBitmap? icon)
    {
        icon = null;
        var priority = CallerPriority;
        string? path;
        lock (_gate)
        {
            if (!_bdspPaths.TryGetValue(look.CacheKey, out path))
            {
                path = BdspIcons.Candidates(look)
                    .Select(candidate => Path.Combine(FileSystem.AppDataDirectory, candidate))
                    .FirstOrDefault(File.Exists);
                _bdspPaths[look.CacheKey] = path;
            }
            if (path is null)
            {
                // Not in the add-on, or not downloaded yet: pixel sprite until it arrives.
                if (_awaitingAddOn.Count < 512) _awaitingAddOn[look.CacheKey] = onLoaded;
                return true;
            }
            var key = "bdsp-" + path;
            if (_cache.TryGetValue(key, out icon)) return true;
            if (!Asks(key, onLoaded, priority)) return false;
        }

        var file = path;
        Task.Run(async () =>
        {
            SKBitmap? bitmap = null;
            try
            {
                var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                bitmap = await DecodeAsync("bdsp-" + file, () => SKBitmap.Decode(bytes)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            lock (_gate)
            {
                _loading.Remove("bdsp-" + file);
                bitmap?.SetImmutable();
                Store("bdsp-" + file, bitmap); // an unreadable file caches null: pixel sprite from then on
            }
            Tell("bdsp-" + file);
        });
        return false;
    }

    /// <summary>
    /// Streams <paramref name="url"/> to a temporary file and renames it into place, so an
    /// interrupted download never leaves a truncated file the cache would trust forever.
    /// </summary>
    private static async Task DownloadToDiskAsync(string url, string diskPath, CancellationToken cancellationToken)
    {
        if (File.Exists(diskPath)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(diskPath)!);
        var temporary = diskPath + ".part";
        try
        {
            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var target = File.Create(temporary);
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }
            File.Move(temporary, diskPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (IOException) { }
            throw;
        }
    }

    private async Task<SKBitmap?> LoadWithFallbackAsync(SpriteLook look, string key)
    {
        // SpriteCatalog owns the naming and the fidelity order (exact form shiny → exact
        // form → PKHeX artwork → base form → "?"); the first bundled asset that exists wins.
        foreach (var candidate in SpriteCatalog.BundledCandidates(look))
        {
            try
            {
                var bytes = await ReadPackageAssetAsync(candidate.Path).ConfigureAwait(false);
                return await DecodeAsync(key, () => TrimTransparentMargins(AssetDecodeGate.DecodeScaled(bytes, MaxSpriteSide))).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                // Try next fallback.
            }
            catch (Exception)
            {
                return null; // Decode failure - don't retry other candidates.
            }
        }
        return null;
    }

    private static async Task<byte[]> ReadPackageAssetAsync(string path)
    {
        await using var stream = await FileSystem.OpenAppPackageFileAsync(path).ConfigureAwait(false);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy).ConfigureAwait(false);
        return copy.ToArray();
    }

    /// <summary>
    /// PKHeX sprite PNGs carry generous transparent padding; cropping to the opaque
    /// bounding box (plus a small breath) lets the creature fill its box slot.
    /// </summary>
    private static SKBitmap? TrimTransparentMargins(SKBitmap? source)
    {
        if (source is null) return null;

        // Scan the raw pixel buffer once: GetPixel per pixel is a separate interop hop each
        // time, thousands of them per sprite. Both 8888 layouts keep alpha in byte 3.
        var span = source.GetPixelSpan();
        var bpp = source.BytesPerPixel;
        if (span.IsEmpty || bpp < 4 || source.ColorType is not (SKColorType.Rgba8888 or SKColorType.Bgra8888))
            return source; // unknown layout: skip trimming rather than risk misreading

        var width = source.Width;
        var height = source.Height;
        var rowBytes = source.RowBytes;
        int left = width, top = height, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
        {
            var rowStart = y * rowBytes;
            for (var x = 0; x < width; x++)
            {
                if (span[rowStart + x * bpp + 3] <= 16) continue;
                if (x < left) left = x;
                if (x > right) right = x;
                if (y < top) top = y;
                if (y > bottom) bottom = y;
            }
        }
        if (right < 0) return source; // fully transparent - keep as-is

        const int breath = 2;
        left = Math.Max(0, left - breath);
        top = Math.Max(0, top - breath);
        right = Math.Min(source.Width - 1, right + breath);
        bottom = Math.Min(source.Height - 1, bottom + breath);
        if (left == 0 && top == 0 && right == source.Width - 1 && bottom == source.Height - 1)
            return source;

        var cropped = new SKBitmap(right - left + 1, bottom - top + 1);
        using var canvas = new SKCanvas(cropped);
        canvas.DrawBitmap(source, new SKRect(left, top, right + 1, bottom + 1), new SKRect(0, 0, cropped.Width, cropped.Height));
        source.Dispose();
        return cropped;
    }
}
