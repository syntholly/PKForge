using System.Buffers.Binary;
using SkiaSharp;

namespace PKForge.App.Services;

/// <summary>A wrapper stored by the shared asset cache can report the pixels it retains.</summary>
internal interface IAssetMemoryFootprint
{
    long EstimatedMemoryBytes { get; }
}

/// <summary>
/// Reads and decodes bundled art off the paint thread. A paint gets the cached result or a
/// placeholder; only the canvases that asked for a pending asset are repainted when it arrives.
/// </summary>
internal static class PackageAssetCache
{
    private const int MaximumEntries = 192;
    private const int MaximumAssetBytes = 16 * 1024 * 1024;
    private const long MaximumCachedPixelBytes = 24L * 1024 * 1024;

    private sealed class Entry(Type resultType, AssetDecodePriority priority)
    {
        private int _priority = (int)priority;

        public Type ResultType { get; } = resultType;
        public TaskCompletionSource<object?> Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object? Value { get; set; }
        public bool Ready { get; set; }
        public long EstimatedBytes { get; set; }
        public Dictionary<long, WeakReference<FrameInvalidator>> Subscribers { get; } = [];
        public AssetDecodePriority Priority => (AssetDecodePriority)Volatile.Read(ref _priority);

        public void Promote(AssetDecodePriority priority)
        {
            var wanted = (int)priority;
            var current = Volatile.Read(ref _priority);
            while (wanted < current)
            {
                var previous = Interlocked.CompareExchange(ref _priority, wanted, current);
                if (previous == current) return;
                current = previous;
            }
        }

        public void Subscribe(FrameInvalidator frame) => Subscribers.TryAdd(frame.Id, new WeakReference<FrameInvalidator>(frame));

        public FrameInvalidator[] TakeSubscribers()
        {
            var frames = new List<FrameInvalidator>(Subscribers.Count);
            foreach (var subscriber in Subscribers.Values)
                if (subscriber.TryGetTarget(out var frame)) frames.Add(frame);
            Subscribers.Clear();
            return [.. frames];
        }
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);
    private static readonly Queue<string> Eviction = new();
    private static long _cachedPixelBytes;

    static PackageAssetCache() => ArtMemory.OnTrim(typeof(PackageAssetCache), Clear);

    /// <summary>A bundled image for a paint path. Null means it is still loading or is missing.</summary>
    public static SKImage? Image(string asset, AssetDecodePriority? priority = null) => Get(
        "image:" + asset,
        asset,
        static bytes => DecodeImage(bytes, 0),
        priority);

    /// <summary>A bundled image decoded near its largest displayed side, with a distinct cache key.</summary>
    public static SKImage? ImageScaled(string asset, int maximumDimension, AssetDecodePriority? priority = null) => Get(
        $"image:{asset}|max:{maximumDimension}",
        asset,
        bytes => DecodeImage(bytes, maximumDimension),
        priority);

    private static SKImage? DecodeImage(byte[] bytes, int maximumDimension)
    {
        using var bitmap = maximumDimension > 0 ? AssetDecodeGate.DecodeScaled(bytes, maximumDimension) : SKBitmap.Decode(bytes);
        return bitmap is null ? null : SKImage.FromBitmap(bitmap);
    }

    /// <summary>
    /// A cached package asset transformed once on a background worker. The key must describe
    /// the transformation as well as the file when multiple results can be made from one asset.
    /// </summary>
    public static T? Get<T>(string key, string asset, Func<byte[], T?> transform, AssetDecodePriority? priority = null) where T : class
    {
        var entry = GetOrStart(key, () => ReadAsync(asset), transform, ResolvePriority(priority));
        return GetReady<T>(entry, subscribe: true);
    }

    /// <summary>Loads generated or embedded bytes on the same background worker as package art.</summary>
    public static T? GetFromBytes<T>(string key, Func<byte[]> readBytes, Func<byte[], T?> transform, AssetDecodePriority? priority = null) where T : class
    {
        var entry = GetOrStart(key, () => Task.FromResult(readBytes()), transform, ResolvePriority(priority));
        return GetReady<T>(entry, subscribe: true);
    }

    /// <summary>Reads and transforms a cached local art file without doing disk or decode work during paint.</summary>
    public static T? GetFile<T>(string key, string path, Func<byte[], T?> transform, AssetDecodePriority? priority = null) where T : class
    {
        var entry = GetOrStart(key, () => ReadFileAsync(path), transform, ResolvePriority(priority));
        return GetReady<T>(entry, subscribe: true);
    }

    /// <summary>Waits for the same background load used by paint paths.</summary>
    public static async Task<T?> GetAsync<T>(string key, string asset, Func<byte[], T?> transform,
        AssetDecodePriority priority = AssetDecodePriority.Interactive) where T : class
    {
        var entry = GetOrStart(key, () => ReadAsync(asset), transform, priority);
        return (T?)await entry.Loaded.Task.ConfigureAwait(false);
    }

    private static AssetDecodePriority ResolvePriority(AssetDecodePriority? requested) =>
        requested ?? (FrameInvalidator.Painting is null ? AssetDecodePriority.Interactive : AssetDecodePriority.Visible);

    private static T? GetReady<T>(Entry entry, bool subscribe) where T : class
    {
        lock (Gate)
        {
            if (entry.Ready) return (T?)entry.Value;
            if (subscribe && FrameInvalidator.Painting is { } frame) entry.Subscribe(frame);
            return null;
        }
    }

    private static Entry GetOrStart<T>(string key, Func<Task<byte[]>> readBytes, Func<byte[], T?> transform,
        AssetDecodePriority priority) where T : class
    {
        Entry entry;
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out entry!))
            {
                if (entry.ResultType != typeof(T)) throw new InvalidOperationException($"Package art cache key '{key}' was reused for another type.");
                entry.Promote(priority);
                return entry;
            }

            entry = new Entry(typeof(T), priority);
            Entries.Add(key, entry);
        }

        _ = Task.Run(() => LoadAsync(key, readBytes, transform, entry));
        return entry;
    }

    private static async Task LoadAsync<T>(string key, Func<Task<byte[]>> readBytes, Func<byte[], T?> transform, Entry entry) where T : class
    {
        T? value = null;
        byte[]? encoded = null;
        try
        {
            encoded = await readBytes().ConfigureAwait(false);
            if (encoded.Length > MaximumAssetBytes)
                throw new InvalidDataException($"Art for cache key {key} exceeds the {MaximumAssetBytes / 1024 / 1024} MB limit.");
            if (typeof(T) == typeof(byte[])) value = (T)(object)encoded;
            else value = await AssetDecodeGate.RunWithPriorityAsync(() => transform(encoded), () => entry.Priority).ConfigureAwait(false);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Warn("art", $"Art for cache key {key} could not be loaded: {error.GetType().Name}: {error.Message}");
        }

        FrameInvalidator[] subscribers;
        lock (Gate)
        {
            entry.Value = value;
            entry.EstimatedBytes = value is null || encoded is null ? 0 : EstimateBytes(value, encoded);
            entry.Ready = true;
            if (Entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
            {
                _cachedPixelBytes += entry.EstimatedBytes;
                Eviction.Enqueue(key);
                TrimCache(key);
            }
            subscribers = entry.TakeSubscribers();
            entry.Loaded.TrySetResult(value);
        }

        if (value is not null)
            foreach (var frame in subscribers) frame.AssetReady();
    }

    private static long EstimateBytes(object value, byte[] encoded)
    {
        var estimated = value switch
        {
            byte[] bytes => bytes.LongLength,
            SKImage image => (long)image.Width * image.Height * 4,
            SKBitmap bitmap => (long)bitmap.RowBytes * bitmap.Height,
            IAssetMemoryFootprint footprint => Math.Max(0, footprint.EstimatedMemoryBytes),
            _ => EstimatePngPixelBytes(encoded),
        };
        // The exact size above the budget is immaterial; this keeps malformed PNG headers
        // from overflowing the running total.
        return Math.Min(estimated, MaximumCachedPixelBytes + 1);
    }

    private static long EstimatePngPixelBytes(byte[] encoded)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (encoded.Length < 24 || !encoded.AsSpan(0, 8).SequenceEqual(signature)) return encoded.LongLength;
        var width = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(encoded.AsSpan(20, 4));
        if (width == 0 || height == 0) return encoded.LongLength;
        var bytes = (ulong)width * height * 4;
        return bytes > long.MaxValue ? long.MaxValue : (long)bytes;
    }

    private static async Task<byte[]> ReadAsync(string asset)
    {
        await using var source = await FileSystem.OpenAppPackageFileAsync(asset).ConfigureAwait(false);
        return await ReadLimitedAsync(source, asset).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadFileAsync(string path)
    {
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadLimitedAsync(source, path).ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream source, string name)
    {
        using var copy = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), CancellationToken.None).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > MaximumAssetBytes) throw new InvalidDataException($"Art file {name} exceeds the {MaximumAssetBytes / 1024 / 1024} MB limit.");
            await copy.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
        }
        return copy.ToArray();
    }

    private static void TrimCache(string keepKey)
    {
        var skipped = 0;
        while ((Entries.Count > MaximumEntries || _cachedPixelBytes > MaximumCachedPixelBytes) && Eviction.TryDequeue(out var oldest))
        {
            if (oldest == keepKey)
            {
                Eviction.Enqueue(oldest);
                if (++skipped >= Eviction.Count) break;
                continue;
            }
            if (Entries.TryGetValue(oldest, out var entry) && entry.Ready)
            {
                Entries.Remove(oldest);
                _cachedPixelBytes -= entry.EstimatedBytes;
                skipped = 0;
            }
        }
    }

    private static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
            Eviction.Clear();
            _cachedPixelBytes = 0;
        }
    }
}
