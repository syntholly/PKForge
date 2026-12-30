using System.Runtime.CompilerServices;
using Microsoft.Maui.Controls;
using SkiaSharp.Views.Maui.Controls;

namespace PKForge.App.Services;

/// <summary>
/// Collapses a burst of repaint requests into a single queued InvalidateSurface.
/// When a whole box of sprites finishes loading at once, the canvas repaints once -
/// not once per sprite - and background callbacks are marshalled to the UI thread safely.
/// </summary>
public sealed class FrameInvalidator
{
    private static readonly object RegistryGate = new();
    private static readonly ConditionalWeakTable<SKCanvasView, FrameInvalidator> KnownCanvases = new();
    private static int _visibleInvalidationPending;
    private static long _nextId;
    [ThreadStatic] private static FrameInvalidator? _painting;
    private readonly SKCanvasView _view;
    private readonly Action? _requested;
    private int _pending;
    private int _assetReadyPending;
    private int _forcePending;

    internal long Id { get; } = Interlocked.Increment(ref _nextId);

    /// <summary>The canvas whose guarded paint is currently running on this thread, if any.</summary>
    internal static FrameInvalidator? Painting => _painting;

    /// <summary>A stack-safe, allocation-free scope for identifying assets requested while painting.</summary>
    public readonly struct PaintScope : IDisposable
    {
        private readonly FrameInvalidator? _previous;
        private readonly bool _entered;

        internal PaintScope(FrameInvalidator frame)
        {
            _previous = _painting;
            _entered = true;
            _painting = frame;
        }

        public void Dispose()
        {
            if (_entered) _painting = _previous;
        }
    }

    public FrameInvalidator(SKCanvasView view, Action? requested = null)
    {
        _view = view;
        _requested = requested;
        Register(view, this);
    }

    private FrameInvalidator(SKCanvasView view) => _view = view;

    private static void Register(SKCanvasView view, FrameInvalidator frame)
    {
        lock (RegistryGate) KnownCanvases.AddOrUpdate(view, frame);
    }

    /// <summary>Tracks paint-only canvases as well as views with an explicit frame invalidator.</summary>
    public static FrameInvalidator Watch(SKCanvasView view)
    {
        lock (RegistryGate)
        {
            if (KnownCanvases.TryGetValue(view, out var frame)) return frame;
            frame = new FrameInvalidator(view);
            KnownCanvases.Add(view, frame);
            return frame;
        }
    }

    /// <summary>Starts a guarded paint and returns the frame that owns it.</summary>
    public static PaintScope EnterPaint(SKCanvasView view)
    {
        return new PaintScope(Watch(view));
    }

    /// <summary>Enters a paint when the view's frame has already been captured by its event handler.</summary>
    public static PaintScope EnterPaint(FrameInvalidator frame) => new(frame);

    /// <summary>Repaints the visible canvases after an asynchronously loaded shared asset arrives.</summary>
    public static void InvalidateVisible()
    {
        if (Interlocked.Exchange(ref _visibleInvalidationPending, 1) == 1) return;
        _ = FlushVisibleAsync();
    }

    private static async Task FlushVisibleAsync()
    {
        // Several small icons often finish together. Give them one display frame to join
        // the same invalidation instead of repainting every active page for each icon.
        await Task.Delay(TimeSpan.FromMilliseconds(16)).ConfigureAwait(false);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            // Clear before taking the snapshot. A load that finishes while the views are
            // being invalidated can queue one more pass and cannot get lost in this batch.
            Interlocked.Exchange(ref _visibleInvalidationPending, 0);
            FrameInvalidator[] frames;
            lock (RegistryGate) frames = [.. KnownCanvases.ToArray().Select(pair => pair.Value)];
            foreach (var frame in frames)
                if (IsEffectivelyVisible(frame._view)) frame.Request();
        });
    }

    internal bool IsEffectivelyVisible() => IsEffectivelyVisible(_view);

    private static bool IsEffectivelyVisible(SKCanvasView view)
    {
        if (view.Handler is null) return false;
        for (Element? parent = view; parent is not null; parent = parent.Parent)
            if (parent is VisualElement visual && !visual.IsVisible) return false;
        return true;
    }

    /// <summary>Repaints this canvas after an asset it requested finishes loading.</summary>
    internal void AssetReady()
    {
        Interlocked.Exchange(ref _assetReadyPending, 1);
        QueueInvalidation();
    }

    public void Request()
    {
        // Told on every request, coalesced or not, from whichever thread asked.
        _requested?.Invoke();
        Interlocked.Exchange(ref _forcePending, 1);
        QueueInvalidation();
    }

    private void QueueInvalidation()
    {
        // If a repaint is already queued, drop this one: the pending paint will show
        // whatever finished in the meantime. Mark before posting so a burst of background
        // loads adds at most one main-thread callback per canvas.
        if (Interlocked.Exchange(ref _pending, 1) == 1) return;
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Interlocked.Exchange(ref _pending, 0);
            var notify = Interlocked.Exchange(ref _assetReadyPending, 0) == 1;
            var force = Interlocked.Exchange(ref _forcePending, 0) == 1;
            if (notify) _requested?.Invoke();
            if (force || IsEffectivelyVisible(_view)) _view.InvalidateSurface();
        });
    }
}
