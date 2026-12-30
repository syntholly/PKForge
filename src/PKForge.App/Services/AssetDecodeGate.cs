namespace PKForge.App.Services;

internal enum AssetDecodePriority
{
    Visible,
    Interactive,
    Background,
}

/// <summary>
/// Keeps background image work from using most of a handheld's CPU while the UI is drawing
/// and handling input. Visible work gets the next decoder; speculative work waits behind it.
/// </summary>
internal static class AssetDecodeGate
{
    private static readonly object Gate = new();
    private static readonly int MaximumConcurrent = Math.Clamp(Environment.ProcessorCount / 4, 1, 3);
    private static readonly List<Waiter> Waiting = [];
    private static int _active;
    private static long _nextSequence;

    private sealed class Waiter(Func<AssetDecodePriority> priority, long sequence)
    {
        public Func<AssetDecodePriority> Priority { get; } = priority;
        public long Sequence { get; } = sequence;
        public TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Runs one CPU-bound decode away from the UI thread and within the shared limit.</summary>
    public static Task<T> RunAsync<T>(Func<T> decode, AssetDecodePriority? priority = null)
    {
        // Capture the paint context before the worker starts; it is thread-local to the UI paint.
        var requested = priority ?? (FrameInvalidator.Painting is null
            ? AssetDecodePriority.Interactive
            : AssetDecodePriority.Visible);
        return RunWithPriorityAsync(decode, () => requested);
    }

    /// <summary>Acquires a shared decode slot for a short multi-step operation.</summary>
    public static Task WaitAsync()
    {
        var requested = FrameInvalidator.Painting is null ? AssetDecodePriority.Interactive : AssetDecodePriority.Visible;
        return AcquireAsync(() => requested);
    }

    /// <summary>Acquires a slot with a priority that can rise while work waits in the queue.</summary>
    internal static Task WaitAsync(Func<AssetDecodePriority> priority) => AcquireAsync(priority);

    /// <summary>Releases a slot acquired by <see cref="WaitAsync()"/>.</summary>
    public static void Release() => ReleaseSlot();

    /// <summary>Runs work whose priority can rise while it waits, such as a package image used by a paint.</summary>
    internal static async Task<T> RunWithPriorityAsync<T>(Func<T> decode, Func<AssetDecodePriority> priority)
    {
        await AcquireAsync(priority).ConfigureAwait(false);
        try { return await Task.Run(decode).ConfigureAwait(false); }
        finally { ReleaseSlot(); }
    }

    private static Task AcquireAsync(Func<AssetDecodePriority> priority)
    {
        lock (Gate)
        {
            if (_active < MaximumConcurrent && Waiting.Count == 0)
            {
                _active++;
                return Task.CompletedTask;
            }

            var waiter = new Waiter(priority, _nextSequence++);
            Waiting.Add(waiter);
            return waiter.Ready.Task;
        }
    }

    private static void ReleaseSlot()
    {
        Waiter? next = null;
        lock (Gate)
        {
            if (Waiting.Count == 0)
            {
                _active--;
                return;
            }

            var best = 0;
            for (var i = 1; i < Waiting.Count; i++)
            {
                var candidatePriority = PriorityOf(Waiting[i]);
                var bestPriority = PriorityOf(Waiting[best]);
                if ((int)candidatePriority < (int)bestPriority
                    || candidatePriority == bestPriority && Waiting[i].Sequence < Waiting[best].Sequence)
                    best = i;
            }
            next = Waiting[best];
            Waiting.RemoveAt(best);
            // The occupied slot is transferred directly to the selected waiter.
        }
        next.Ready.TrySetResult(true);
    }

    private static AssetDecodePriority PriorityOf(Waiter waiter)
    {
        try { return waiter.Priority(); }
        catch { return AssetDecodePriority.Interactive; }
    }

    /// <summary>
    /// Decodes to a supported smaller size when the codec allows it. If it does not, decodes
    /// once and shrinks the temporary bitmap before returning, so cached art stays bounded.
    /// </summary>
    public static SkiaSharp.SKBitmap? DecodeScaled(byte[] encoded, int maximumDimension)
    {
        if (maximumDimension <= 0) return SkiaSharp.SKBitmap.Decode(encoded);

        using var data = SkiaSharp.SKData.CreateCopy(encoded);
        using var codec = SkiaSharp.SKCodec.Create(data);
        if (codec is null) return null;

        var source = codec.Info;
        var largest = Math.Max(source.Width, source.Height);
        if (largest <= maximumDimension) return SkiaSharp.SKBitmap.Decode(codec);

        var scale = maximumDimension / (float)largest;
        var desiredWidth = Math.Max(1, (int)MathF.Round(source.Width * scale));
        var desiredHeight = Math.Max(1, (int)MathF.Round(source.Height * scale));
        var targetSize = codec.GetScaledDimensions(scale);
        if (targetSize.Width <= 0 || targetSize.Height <= 0) return null;
        if (targetSize.Width >= source.Width && targetSize.Height >= source.Height)
            targetSize = new SkiaSharp.SKSizeI(desiredWidth, desiredHeight);
        var targetInfo = new SkiaSharp.SKImageInfo(targetSize.Width, targetSize.Height,
            SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);

        var sampled = SkiaSharp.SKBitmap.Decode(codec, targetInfo);
        if (sampled is not null && (sampled.Width < source.Width || sampled.Height < source.Height)) return sampled;
        sampled?.Dispose();

        // Some formats cannot scale inside their codec. Retain only the display-sized result.
        targetInfo = new SkiaSharp.SKImageInfo(desiredWidth, desiredHeight,
            SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Premul);
        using var whole = SkiaSharp.SKBitmap.Decode(encoded);
        if (whole is null) return null;
        return whole.Resize(targetInfo, new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.Linear));
    }
}
