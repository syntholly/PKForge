using PKForge.App.ViewModels;
using PKForge.Domain;

namespace PKForge.App.Views;

/// <summary>One read-only search across the linked save shelf and PKForge's Bank.</summary>
internal static class CollectionSearchWindow
{
    private const int ResultsShown = 80;

    public static async Task ShowAsync(
        Grid host,
        SaveLibraryViewModel library,
        IBankService? bank,
        Func<DetectedSave, Task>? openSave,
        Func<BankEntry, Task>? openBankEntry)
    {
        var query = await TextPopup.ShowLineAsync(host, "Find Pokémon", "Species, Pokédex number or nickname · Saves + Bank", confirm: "Find", maxLength: 32);
        if (string.IsNullOrWhiteSpace(query)) return;

        var saves = library.Entries.Count();
        var bankCount = bank?.Count ?? 0;
        var wait = LoadingOverlay.Show(host, "Searching your collection…", $"Reading {saves} saves and {bankCount} Bank entries. Nothing is changed.");
        IReadOnlyList<CollectionSearchHit> hits;
        try
        {
            IReadOnlyList<BankEntry> entries = bank is { } service
                ? await Task.Run<IReadOnlyList<BankEntry>>(() => service.GetAll(), wait.Cancellation.Token)
                : [];
            hits = await library.SearchCollectionAsync(query, entries, cancellation: wait.Cancellation.Token, bankService: bank);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        finally
        {
            wait.Close();
        }

        if (hits.Count == 0)
        {
            await PadMenu.ShowAsync(host, "No matches", $"Nothing named “{query.Trim()}” was found in your saves or Bank.", "OK");
            return;
        }

        var repeatedSpecies = hits.GroupBy(hit => (hit.Species, hit.Form)).Count(group => group.Count() > 1);
        var visible = hits.Take(ResultsShown).ToArray();
        var note = $"{hits.Count} Pokémon found · {repeatedSpecies} species appear in more than one place. Best IV spreads come first within each species."
            + (hits.Count > visible.Length ? $" Showing the first {visible.Length}." : "")
            + " Select a save to open it; Bank matches include their box and slot.";
        var choices = visible.Select((hit, index) => new PadOption(
            $"{index + 1}. {(hit.Shiny ? "Shiny " : "")}{(hit.IsEgg ? "Egg · " : "")}{hit.Name}",
            Detail: hit.IVSummary is { } iv ? $"{hit.Location} · {iv}" : hit.Location)).ToArray();
        var picked = await PadMenu.ShowListAsync(host, "Collection search", note, choices);
        if (picked is null) return;
        var selected = Array.FindIndex(choices, option => option.Label == picked);
        if (selected < 0) return;

        var match = visible[selected];
        if (match.Save is { } save && openSave is not null)
        {
            await openSave(save);
            return;
        }
        if (match.BankEntry is { } bankEntry && openBankEntry is not null)
        {
            await openBankEntry(bankEntry);
            return;
        }
        await PadMenu.ShowAsync(host, match.Name, match.Location, "OK");
    }
}
