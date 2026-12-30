using System.Collections.Concurrent;
using PKForge.App.Services;
using PKForge.App.Theme;
using PKForge.Chrome;
using PKForge.Domain;
using PKForge.Engine;
using SkiaSharp;

namespace PKForge.App.Views;

internal sealed record RibbonArtImage(SKImage Image, SKRectI Drawn) : IAssetMemoryFootprint
{
    public long EstimatedMemoryBytes => (long)Image.Width * Image.Height * 4;
}

/// <summary>
/// Cross-format Pokérus and ribbon editor. The engine reports exactly what the current
/// Pokémon structure can store; this surface never guesses from the save generation.
/// </summary>
public static class AwardsEditor
{
    private static readonly ConcurrentDictionary<string, Lazy<Task<string?>>> RibbonFiles = new(StringComparer.Ordinal);

    internal static async Task<bool> EditPokerusAsync(Grid host, ISaveEngineSession session, int box, int slot)
    {
        var current = session.GetPokerus(box, slot);
        var choice = await EditorMenu.ShowAsync(host, "POKéRUS",
            null,
            new PadOption("Infect", IconPath: "pokerus-infected", Accent: UiTokens.GiftRed, Detail: "Can spread it to the party."),
            new PadOption("Cure", IconPath: "pokerus-cured", Accent: UiTokens.Green, Detail: "Keeps the EV boost, no longer spreads."),
            new PadOption("Clear / susceptible", Glyph: "○", Accent: UiTokens.Ink1, Detail: "Can catch it again."));
        if (choice is null) return false;

        var status = choice switch
        {
            "Infect" => PokerusStatus.Infectious,
            "Cure" => PokerusStatus.Cured,
            _ => PokerusStatus.Susceptible,
        };
        if (status == current.Status) return false;
        session.SetPokerus(box, slot, status);
        return true;
    }

    /// <summary>A ribbon edit the engine may refuse: the refusal becomes a message, never a crash.</summary>
    internal static bool TryEdit(Func<int> edit, out int result, out string refusal)
    {
        try
        {
            result = edit();
            refusal = "";
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            result = 0;
            refusal = $"This change can't be made. {ErrorText.Plain(error)}";
            return false;
        }
    }

    internal static async Task<bool> EditAffixedRibbonAsync(Grid host, ISaveEngineSession session, int box, int slot)
    {
        var info = session.GetAffixedRibbon(box, slot);
        var items = new List<PickItem> { new(-1, "□ No title") };
        items.AddRange(await Task.WhenAll(info.Choices.Select(async ribbon =>
            new PickItem(ribbon.Id, $"{(ribbon.Id == info.SelectedIndex ? "✓" : "□")} {ribbon.Name}",
                await RibbonIconPathAsync($"Ribbon{(PKHeX.Core.RibbonIndex)ribbon.Id}")))));
        var picked = await PickerMenu.ShowAsync(host, "Select title", items);
        if (picked is null || picked.Id == info.SelectedIndex) return false;

        session.SetAffixedRibbon(box, slot, picked.Id);
        return true;
    }

    /// <summary>The package asset name used by Skia painters, which can load it asynchronously.</summary>
    internal static string RibbonAssetPath(string id, int maxValue = 1, int value = 0) =>
        $"ribbons/{RibbonEntry.ArtName(id, maxValue, value)}.png";

    /// <summary>One decoded ribbon picture and its opaque bounds, shared by both save editors.</summary>
    internal static RibbonArtImage? RibbonImage(string? asset) => string.IsNullOrEmpty(asset) ? null
        : PackageAssetCache.Get("ribbon-art:" + asset, asset, static bytes =>
        {
            using var bitmap = SKBitmap.Decode(bytes);
            return bitmap is null ? null : new RibbonArtImage(SKImage.FromBitmap(bitmap), ChipArt.Bounds(bitmap));
        });

    /// <summary>A picker's file path; package art is copied away from the UI thread once per ribbon.</summary>
    internal static Task<string?> RibbonIconPathAsync(string id, int maxValue = 1, int value = 0)
    {
        var asset = RibbonAssetPath(id, maxValue, value);
        return RibbonFiles.GetOrAdd(asset, static path => new Lazy<Task<string?>>(
            () => CopyRibbonAsync(path), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private static async Task<string?> CopyRibbonAsync(string asset)
    {
        try { return await AppPackage.PathOfAsync(asset).ConfigureAwait(false); }
        catch (Exception error) when (error is not OutOfMemoryException) { return null; }
    }

    /// <summary>Medals after PKHeX's SuperTrainingEditor, kept legal: none on an egg or a Pokémon
    /// that never visited a Gen 6 game, never the distribution ones.</summary>
    internal static async Task<bool> EditSuperTrainingAsync(Grid host, ISaveEngineSession session, int box, int slot)
    {
        if (SuperTrainingService.GetMedals(session, box, slot) is not { } medals) return false;
        var detail = $"Regular {medals.Regular}/{MonSuperTraining.RegularCount} · secret {medals.Secret}/{MonSuperTraining.SecretCount}" +
            (medals.HasSecretFlags
                ? $"{Environment.NewLine}Secret Super Training {(medals.SecretUnlocked ? "unlocked" : "locked")}{(medals.SupremelyTrained ? " · supremely trained" : "")}"
                : "");
        if (!medals.CanTrain)
        {
            await EditorMenu.ShowAsync(host, "Super Training",
                detail + Environment.NewLine + "Only a Pokémon that visited X, Y, Omega Ruby or Alpha Sapphire can earn medals.", "OK");
            return false;
        }

        const string regular = "Earn the regular medals";
        const string all = "Earn every medal";
        const string clear = "Clear every medal";
        var choice = await EditorMenu.ShowAsync(host, "Super Training", detail,
            new PadOption(regular, Detail: medals.HasSecretFlags ? "The 18 regular medals; Secret Super Training opens." : "The 18 regular medals."),
            new PadOption(all, Detail: "All 30 medals, secret ones too."),
            new PadOption(clear, Glyph: "○", Accent: UiTokens.Ink1));
        switch (choice)
        {
            case regular: SuperTrainingService.CompleteRegular(session, box, slot); return true;
            case all: SuperTrainingService.CompleteAll(session, box, slot); return true;
            case clear: SuperTrainingService.ClearAll(session, box, slot); return true;
            default: return false;
        }
    }
}
