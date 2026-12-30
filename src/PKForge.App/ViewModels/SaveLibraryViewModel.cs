using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PKForge.App.Services;
using PKForge.Domain;
using PKForge.Engine;

namespace PKForge.App.ViewModels;

/// <summary>One save in the library, with how many snapshots the player keeps of it.</summary>
public sealed record SaveLibraryRow(SaveLibraryEntry Entry, int Snapshots)
{
    /// <summary>The other files of the same playthrough (its copies), newest first.</summary>
    public IReadOnlyList<SaveLibraryRow> Versions { get; init; } = [];

    public string Title => Entry.Title;
    public string? ArtLabel => Entry.Save.ArtLabel;
    public int Generation => Entry.Save.Generation;
    public string Who => Entry.Who;

    /// <summary>The row's right side: why it is off the shelf, and its snapshots.</summary>
    public string Tag
    {
        get
        {
            var parts = new List<string>(3);
            if (Entry.Tag.Length > 0) parts.Add(Entry.Tag);
            if (Snapshots > 0) parts.Add(Snapshots == 1 ? "1 snapshot" : $"{Snapshots} snapshots");
            if (Versions.Count > 0) parts.Add(Versions.Count == 1 ? "1 other version" : $"{Versions.Count} other versions");
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>A filter of the library with how many saves it shows.</summary>
public sealed record SaveLibraryChip(SaveLibraryFilter Filter, string Label, int Count);

/// <summary>One Pokémon found in a linked save or in the Bank.</summary>
public sealed record CollectionSearchHit(
    int Species, int Form, bool Shiny, bool IsEgg, string Name, string Location,
    DetectedSave? Save = null, BankEntry? BankEntry = null)
{
    public IReadOnlyList<int>? IVs { get; init; }
    public int? IVMaximum { get; init; }
    public int? IVTotal => IVs is { Count: 6 } values ? values.Sum() : null;
    public double? IVScore => IVTotal is { } total ? total / (double)Math.Max(1, IVMaximum ?? 186) : null;
    public string? IVSummary => IVs is { Count: 6 } values && IVTotal is { } total
        ? $"{(IVMaximum == 90 ? "DVs" : "IVs")} {total}/{IVMaximum ?? 186} · {string.Join('/', values)}"
        : null;
}

/// <summary>A small cached row for the all-saves search; Pokémon bytes and sessions are never kept.</summary>
internal readonly record struct CollectionSearchSlot(int Species, int Form, bool Shiny, bool IsEgg, string? Nickname, int Box, int Slot);
internal readonly record struct CollectionSearchIvKey(string DocumentId, DateTimeOffset? LastModified, int Box, int Slot);
internal readonly record struct CollectionSearchIv(int[] Values, int Maximum);

/// <summary>
/// The Saves section: every save file PKForge knows, on the shelf or not, and what the
/// player can do with one without opening it (snapshot it, hide it, put it back).
/// </summary>
public partial class SaveLibraryViewModel(
    SavePickerViewModel picker, IBackupService backups, ISaveFileAccess files, ISaveEngine engine,
    IGameDataService data, IFolderPicker folders, IFolderFileAccess folderFiles,
    ISafeSaveWriter writer) : ObservableObject
{
    private IReadOnlyList<SaveLibraryRow> _all = [];
    private readonly Dictionary<(string DocumentId, DateTimeOffset? LastModified), IReadOnlyList<CollectionSearchSlot>> _searchSlots = [];
    private readonly Dictionary<CollectionSearchIvKey, CollectionSearchIv> _searchIVs = [];

    public ObservableCollection<SaveLibraryRow> Rows { get; } = [];
    public IReadOnlyList<SaveLibraryChip> Chips { get; private set; } = [];
    public int ChipIndex { get; private set; }

    /// <summary>Every save file, whatever the filter shows.</summary>
    public IEnumerable<SaveLibraryEntry> Entries => _all.Select(row => row.Entry);

    /// <summary>One save file with the other files of its playthrough, whatever the filter shows.</summary>
    public SaveLibraryRow? RowOf(string documentId)
    {
        if (_all.FirstOrDefault(row => row.Entry.Save.DocumentId == documentId) is not { } own) return null;
        var group = SaveLibrary.Group(Entries).First(group => SaveLibrary.Holds(group, documentId));
        var others = group.Versions.Prepend(group.Lead).Where(entry => !ReferenceEquals(entry, own.Entry));
        return own with { Versions = [.. others.Select(entry => _all.First(row => ReferenceEquals(row.Entry, entry)))] };
    }

    [ObservableProperty] private string _status = string.Empty;

    /// <summary>Raised when the chips or the active one changed.</summary>
    public event Action? ChipsChanged;

    /// <summary>Raised with what an action just did, to be said as a notice.</summary>
    public event Action<string>? ActionReported;

    private void Report(string outcome)
    {
        Status = outcome;
        ActionReported?.Invoke(outcome);
    }

    public async Task LoadAsync(bool keepStatus = false)
    {
        var active = ChipIndex < Chips.Count ? Chips[ChipIndex].Filter : SaveLibraryFilter.All;
        // A save PKForge wrote meanwhile keeps the date of its scan: what was read of it is read again.
        _insights.Clear();
        _searchSlots.Clear();
        _searchIVs.Clear();
        var snapshots = (await backups.ListAsync())
            .Where(point => point.DocumentId is not null && SaveLibrary.IsSnapshot(point.ChangeDescription))
            .GroupBy(point => point.DocumentId!)
            .ToDictionary(group => group.Key, group => group.Count());
        var entries = SaveLibrary.Build([.. picker.Saves, .. picker.HiddenSaves], DateTimeOffset.Now, SaveDescriptions.EmulatorName);
        _all = [.. entries.Select(entry => new SaveLibraryRow(entry, snapshots.GetValueOrDefault(entry.Save.DocumentId)))];

        // Only the filters that have something to show, so no chip leads to an empty list.
        Chips =
        [
            .. Enum.GetValues<SaveLibraryFilter>()
                .Select(filter => new SaveLibraryChip(filter, SaveLibrary.Label(filter),
                    SaveLibrary.Apply(entries, filter).Count()))
                .Where(chip => chip.Filter == SaveLibraryFilter.All || chip.Count > 0),
        ];
        ChipIndex = Math.Max(0, Chips.ToList().FindIndex(chip => chip.Filter == active));
        ApplyFilter();
        if (!keepStatus) Status = Summary();
    }

    private string Summary()
    {
        if (_all.Count == 0) return "No saves yet. Link an emulator folder or open a save file from Home.";
        var offShelf = _all.Count(row => !row.Entry.OnShelf);
        var total = $"{_all.Count} save {(_all.Count == 1 ? "file" : "files")}";
        return offShelf == 0 ? $"{total}, all on Home." : $"{total}: {_all.Count - offShelf} on Home, {offShelf} hidden or set aside as copies.";
    }

    private void ApplyFilter()
    {
        var filter = Chips[ChipIndex].Filter;
        Rows.Clear();
        // One row per playthrough: its copies are reached as its versions.
        var shown = _all.Where(row => SaveLibrary.Apply([row.Entry], filter).Any()).ToList();
        var byEntry = shown.ToDictionary(row => (object)row.Entry, row => row, ReferenceEqualityComparer.Instance);
        foreach (var group in SaveLibrary.Group(shown.Select(row => row.Entry)))
            Rows.Add(byEntry[group.Lead] with { Versions = [.. group.Versions.Select(version => byEntry[version])] });
        ChipsChanged?.Invoke();
    }

    public void SelectChip(int index)
    {
        if (Chips.Count == 0) return;
        ChipIndex = ((index % Chips.Count) + Chips.Count) % Chips.Count;
        ApplyFilter();
        Status = Summary();
    }

    /// <summary>
    /// Keeps the save file as it is right now under a name of the player's choosing: a pinned
    /// restore point, so it never leaves to make room and can be put back from Restore points.
    /// The file is only read.
    /// </summary>
    public async Task SnapshotAsync(SaveLibraryRow row, string name)
    {
        var save = row.Entry.Save;
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId);
            var snapshot = await Task.Run(() => engine.Open(bytes, save.EngineHint));
            await backups.CreatePinnedAsync(snapshot, SaveLibrary.SnapshotDescription(name), save.DocumentId);
            await LoadAsync(keepStatus: true);
            Report($"Snapshot \"{SaveLibrary.SnapshotName(SaveLibrary.SnapshotDescription(name))}\" kept in Restore points.");
        }
        catch (Exception error) when (error is not OutOfMemoryException) // a damaged save can fail in any way
        {
            Report(Domain.ErrorText.After("The snapshot couldn't be made.", error));
        }
    }

    /// <summary>The other saves of the same game, to compare <paramref name="row"/> with.</summary>
    public IReadOnlyList<SaveLibraryRow> SameGame(SaveLibraryRow row) =>
        [.. _all.Where(other => other.Entry.Save.DocumentId != row.Entry.Save.DocumentId && SameTitle(other, row))];

    /// <summary>Every other title on the shelf, for a side-by-side game progress comparison.</summary>
    public IReadOnlyList<SaveLibraryRow> OtherGames(SaveLibraryRow row) =>
        [.. _all.Where(other => other.Entry.Save.DocumentId != row.Entry.Save.DocumentId && !SameTitle(other, row))];

    /// <summary>Every other save file, whatever game it belongs to.</summary>
    public IReadOnlyList<SaveLibraryRow> OtherSaves(SaveLibraryRow row) =>
        [.. _all.Where(other => other.Entry.Save.DocumentId != row.Entry.Save.DocumentId)];

    private static bool SameTitle(SaveLibraryRow first, SaveLibraryRow second) =>
        first.Entry.Save.Generation == second.Entry.Save.Generation
        && string.Equals(first.Entry.Save.Identity?.GameLabel ?? first.Title,
            second.Entry.Save.Identity?.GameLabel ?? second.Title, StringComparison.OrdinalIgnoreCase);

    public string SpeciesName(int species) =>
        (uint)species < (uint)data.SpeciesNames.Count && data.SpeciesNames[species].Length > 0 ? data.SpeciesNames[species] : $"#{species}";

    /// <summary>
    /// Finds a species name, number or nickname across every detected save and the Bank. The
    /// first search reads each save once; only compact slot facts are cached for this library page.
    /// </summary>
    public async Task<IReadOnlyList<CollectionSearchHit>> SearchCollectionAsync(
        string query, IReadOnlyList<BankEntry> bankEntries, IProgress<string>? progress = null,
        CancellationToken cancellation = default, IBankService? bankService = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(bankEntries);
        query = query.Trim();
        var hits = new List<CollectionSearchHit>();
        var saves = _all.Select(row => row.Entry.Save).DistinctBy(save => save.DocumentId).ToArray();
        for (var i = 0; i < saves.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var save = saves[i];
            progress?.Report($"Reading {save.GameLabel} · {i + 1} of {saves.Length}");
            var slots = await SearchSlotsAsync(save, query, cancellation);
            var matching = slots.Where(slot => Matches(query, slot.Species, slot.Nickname)).ToArray();
            var ivs = await SearchIVsAsync(save, matching, cancellation);
            var game = save.Identity?.GameLabel ?? save.GameLabel;
            foreach (var slot in matching)
            {
                var speciesName = SpeciesName(slot.Species);
                var name = NamedAs(slot.Nickname, speciesName);
                var place = slot.Box < 0 ? "party" : $"Box {slot.Box + 1}, slot {slot.Slot + 1}";
                var file = save.FileName.Length == 0 ? game : $"{game} · {save.FileName}";
                CollectionSearchIv? ivFacts = ivs.TryGetValue((slot.Box, slot.Slot), out var foundIv) ? foundIv : null;
                hits.Add(new CollectionSearchHit(slot.Species, slot.Form, slot.Shiny, slot.IsEgg, name,
                    $"{file} · {place}", Save: save)
                {
                    IVs = ivFacts?.Values,
                    IVMaximum = ivFacts?.Maximum,
                });
            }
        }

        progress?.Report("Checking the Bank");
        foreach (var entry in bankEntries)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Matches(query, entry.Info.Species, entry.Info.Nickname)) continue;
            var ivs = bankService is null ? null : await SearchBankIvsAsync(bankService, entry, cancellation);
            var speciesName = SpeciesName(entry.Info.Species);
            var place = $"PKForge Bank · Box {entry.Box + 1}, slot {entry.Slot + 1}";
            if (!string.IsNullOrWhiteSpace(entry.Info.SourceName)) place += $" · from {entry.Info.SourceName}";
            hits.Add(new CollectionSearchHit(entry.Info.Species, entry.Info.Form, entry.Info.Shiny, false,
                NamedAs(entry.Info.Nickname, speciesName), place, BankEntry: entry)
            {
                IVs = ivs?.Values,
                IVMaximum = ivs?.Maximum,
            });
        }

        return [.. hits.OrderBy(hit => hit.Species).ThenBy(hit => hit.Form)
            .ThenByDescending(hit => hit.IVScore ?? -1).ThenByDescending(hit => hit.Shiny)
            .ThenBy(hit => hit.Location, StringComparer.OrdinalIgnoreCase)];
    }

    private async Task<IReadOnlyList<CollectionSearchSlot>> SearchSlotsAsync(DetectedSave save, string query, CancellationToken cancellation)
    {
        var key = (save.DocumentId, save.LastModified);
        if (_searchSlots.TryGetValue(key, out var known)) return known;
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId, cancellation);
            var read = await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                using var session = engine.OpenSession(bytes, save.EngineHint, save.Format);
                var slots = session.Snapshot.Slots.Where(slot => slot.Species is > 0)
                    .Select(slot => new CollectionSearchSlot(slot.Species!.Value, slot.Form, slot.IsShiny, slot.IsEgg, slot.Nickname, slot.Box, slot.Slot))
                    .DistinctBy(slot => (slot.Box, slot.Slot, slot.Species, slot.Form, slot.Shiny, slot.IsEgg)).ToArray();
                var ivs = new Dictionary<CollectionSearchIvKey, CollectionSearchIv>();
                foreach (var slot in slots.Where(slot => Matches(query, slot.Species, slot.Nickname)))
                {
                    cancellation.ThrowIfCancellationRequested();
                    try
                    {
                        var detail = session.ReadEntity(slot.Box, slot.Slot);
                        if (!detail.IsEmpty && detail.Species == slot.Species && detail.IVs.Count == 6)
                            ivs[new(save.DocumentId, save.LastModified, slot.Box, slot.Slot)] =
                                new([.. detail.IVs], session.Generation <= 2 ? 90 : 186);
                    }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    {
                        AppLog.Warn("saves", $"Reading IVs from {save.FileName}, box {slot.Box}, slot {slot.Slot} failed: {error.GetType().Name}: {error.Message}");
                    }
                }
                return (Slots: slots, IVs: ivs);
            }, cancellation);
            _searchSlots[key] = read.Slots;
            foreach (var (ivKey, facts) in read.IVs) _searchIVs[ivKey] = facts;
            return read.Slots;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Warn("saves", $"Reading {save.FileName} for collection search failed: {error.GetType().Name}: {error.Message}");
            _searchSlots[key] = [];
            return [];
        }
    }

    private async Task<IReadOnlyDictionary<(int Box, int Slot), CollectionSearchIv>> SearchIVsAsync(
        DetectedSave save, IReadOnlyList<CollectionSearchSlot> matching, CancellationToken cancellation)
    {
        var result = new Dictionary<(int Box, int Slot), CollectionSearchIv>();
        var missing = new List<CollectionSearchSlot>();
        foreach (var slot in matching)
        {
            var key = new CollectionSearchIvKey(save.DocumentId, save.LastModified, slot.Box, slot.Slot);
            if (_searchIVs.TryGetValue(key, out var facts)) result[(slot.Box, slot.Slot)] = facts;
            else missing.Add(slot);
        }
        if (missing.Count > 0)
        {
            try
            {
                var bytes = await files.ReadAsync(save.DocumentId, cancellation);
                var loaded = await Task.Run(() =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    using var session = engine.OpenSession(bytes, save.EngineHint, save.Format);
                    var facts = new Dictionary<(int Box, int Slot), CollectionSearchIv>();
                    foreach (var slot in missing.DistinctBy(slot => (slot.Box, slot.Slot)))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        try
                        {
                            var detail = session.ReadEntity(slot.Box, slot.Slot);
                            if (!detail.IsEmpty && detail.Species == slot.Species && detail.IVs.Count == 6)
                                facts[(slot.Box, slot.Slot)] = new([.. detail.IVs], session.Generation <= 2 ? 90 : 186);
                        }
                        catch (Exception error) when (error is not OutOfMemoryException)
                        {
                            AppLog.Warn("saves", $"Reading IVs from {save.FileName}, box {slot.Box}, slot {slot.Slot} failed: {error.GetType().Name}: {error.Message}");
                        }
                    }
                    return facts;
                }, cancellation);
                foreach (var (coordinate, facts) in loaded)
                    _searchIVs[new(save.DocumentId, save.LastModified, coordinate.Box, coordinate.Slot)] = facts;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                AppLog.Warn("saves", $"Reading IV details from {save.FileName} failed: {error.GetType().Name}: {error.Message}");
            }
        }

        foreach (var slot in matching)
            if (_searchIVs.TryGetValue(new(save.DocumentId, save.LastModified, slot.Box, slot.Slot), out var facts))
                result[(slot.Box, slot.Slot)] = facts;
        return result;
    }

    private async Task<CollectionSearchIv?> SearchBankIvsAsync(IBankService bank, BankEntry entry, CancellationToken cancellation)
    {
        try
        {
            return await Task.Run<CollectionSearchIv?>(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                var bytes = bank.GetData(entry.Id);
                using var session = engine.OpenEntitySession(bytes, entry.Info.SourceName, entry.Info.Format);
                if (session is null) return null;
                var detail = session.ReadEntity(0, 0);
                return detail.IsEmpty || detail.IVs.Count != 6 ? null
                    : new CollectionSearchIv([.. detail.IVs], session.Generation <= 2 ? 90 : 186);
            }, cancellation);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            AppLog.Warn("saves", $"Reading Bank IVs for {entry.Id} failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private bool Matches(string query, int species, string? nickname)
    {
        var numeric = query.StartsWith('#') ? query[1..] : query;
        if (int.TryParse(numeric, out var id) && id == species) return true;
        return SpeciesName(species).Contains(query, StringComparison.OrdinalIgnoreCase)
            || (nickname?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);
    }

    private static string NamedAs(string? nickname, string speciesName) =>
        string.IsNullOrWhiteSpace(nickname) || string.Equals(nickname, speciesName, StringComparison.OrdinalIgnoreCase)
            ? speciesName : $"{nickname} ({speciesName})";

    /// <summary>
    /// What the save holds, read from the file without connecting to it: trainer, party,
    /// boxes, Pokédex. Null when the file cannot be read.
    /// </summary>
    public async Task<SaveInsight?> InsightAsync(SaveLibraryRow row)
    {
        var save = row.Entry.Save;
        // Kept per file and date: moving the cursor over the list reads each save once.
        var key = (save.DocumentId, save.LastModified);
        if (_insights.TryGetValue(key, out var known)) return known;
        var insight = await ReadInsightAsync(save);
        _insights[key] = insight;
        return insight;
    }

    private readonly Dictionary<(string, DateTimeOffset?), SaveInsight?> _insights = [];

    private async Task<SaveInsight?> ReadInsightAsync(DetectedSave save)
    {
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId);
            return await Task.Run(() =>
            {
                using var session = engine.OpenSession(bytes, save.EngineHint, save.Format);
                return InsightOf(session, save);
            });
        }
        catch (Exception error)
        {
            // Any failure, PKHeX's own on a damaged or exotic save included: a details read is never fatal.
            AppLog.Warn("saves", $"Reading {save.FileName} for its details failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    /// <summary>What an open save holds, counted.</summary>
    internal static SaveInsight InsightOf(ISaveEngineSession session, DetectedSave save)
    {
        var trainer = session.GetTrainer();
        int seen = 0, caught = 0, total = 0;
        for (var species = 1; species <= session.MaxSpeciesId; species++)
        {
            if (!session.IsDexSpecies(species)) continue;
            total++;
            var entry = session.GetDexEntry(species);
            if (entry.Seen) seen++;
            if (entry.Caught) caught++;
        }
        return SaveInsights.From(session.Snapshot, trainer.Name, trainer.Ids, trainer.Money, save.PlayTime, seen, caught, total)
            with { Badges = session.GetBadges() };
    }

    /// <summary>
    /// A save read whole, to stand beside another: it is only read, and it is not made the game being
    /// played. The caller lets it go. Null when the file can't be read.
    /// </summary>
    public async Task<ReadSave?> ReadWholeAsync(DetectedSave save, CancellationToken cancellation = default)
    {
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId, cancellation);
            return await Task.Run(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                var session = engine.OpenSession(bytes, save.EngineHint, save.Format);
                try
                {
                    var read = ReadSave.Of(save, session, InsightOf(session, save));
                    cancellation.ThrowIfCancellationRequested();
                    return read;
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }, cancellation);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Any failure, the engine's own on a damaged file included: the page says which of the two it is.
            AppLog.Warn("saves", $"Reading {save.FileName} to compare it failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    /// <summary>Why nothing can be written to a save, or null when it can.</summary>
    public string? WhyReadOnly(ReadSave read) => writer.WhyWritesAreRefused(read.Save.DocumentId, read.Snapshot);

    /// <summary>
    /// The Hall of Fame museum: one hall per playthrough on the Home shelf (its newest file),
    /// each read from a copy of its bytes in a session of its own that is never written.
    /// A save that cannot be read is left out.
    /// </summary>
    public async Task<IReadOnlyList<(SaveLibraryRow Row, MuseumHall Hall)>> MuseumAsync()
    {
        if (_all.Count == 0) await LoadAsync(keepStatus: true);
        var shelf = _all.Where(row => row.Entry.OnShelf).ToList();
        var byEntry = shelf.ToDictionary(row => (object)row.Entry, row => row, ReferenceEqualityComparer.Instance);
        var halls = new List<(SaveLibraryRow, MuseumHall)>();
        foreach (var group in SaveLibrary.Group(shelf.Select(row => row.Entry)))
        {
            var row = byEntry[group.Lead];
            if (await ReadHallAsync(row) is { } hall) halls.Add((row, hall));
        }
        AchievementService.Current?.ObserveMuseum(halls.Select(h => h.Item2));
        var order = Museum.Timeline(halls.Select(h => h.Item2));
        return [.. order.Select(hall => halls.First(h => ReferenceEquals(h.Item2, hall)))];
    }

    private async Task<MuseumHall?> ReadHallAsync(SaveLibraryRow row)
    {
        var save = row.Entry.Save;
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId);
            return await Task.Run(() =>
            {
                using var session = engine.OpenSession(bytes, save.EngineHint);
                var trainer = session.GetTrainer();
                int seen = 0, caught = 0, total = 0;
                for (var species = 1; species <= session.MaxSpeciesId; species++)
                {
                    if (!session.IsDexSpecies(species)) continue;
                    total++;
                    var entry = session.GetDexEntry(species);
                    if (entry.Seen) seen++;
                    if (entry.Caught) caught++;
                }
                var held = session.Snapshot.Slots.Once().Count(slot => slot.Species is not null && !slot.IsEgg);
                var hall = new MuseumHall(save.DocumentId, row.Title, save.Generation, trainer.Name, trainer.TID, trainer.Gender,
                    MuseumService.Read(session), held, caught, seen, total, save.LastModified) { Region = GameRegions.Of(save.EngineHint) };
                return MuseumService.WithPeople(session, hall);
            });
        }
        catch (Exception error) when (error is not OutOfMemoryException) // a damaged save can fail in any way
        {
            AppLog.Warn("saves", $"Reading {save.FileName} for the museum failed: {error.Message}");
            return null;
        }
    }

    /// <summary>
    /// Writes a copy of the save file into a folder the player picks: another emulator's save
    /// folder, a sync folder, anywhere. A file already there with that name is left alone:
    /// the copy takes a free name.
    /// </summary>
    public async Task ExportAsync(SaveLibraryRow row)
    {
        var save = row.Entry.Save;
        try
        {
            if (await folders.PickFolderAsync() is not { } folder) return;
            var bytes = await files.ReadAsync(save.DocumentId);
            var existing = (await folderFiles.ListFilesAsync(folder.TreeId)).Select(file => file.DisplayName);
            var name = SaveInsights.FreeFileName(save.FileName, existing);
            await folderFiles.WriteFileAsync(folder.TreeId, name, bytes);
            // A copy written into a linked folder is a save PKForge can now see.
            await picker.RescanAsync();
            await LoadAsync(keepStatus: true);
            var place = folder.DisplayName;
            Report(name == save.FileName
                ? $"Copied to {place}."
                : $"Copied to {place} as \"{name}\".");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Report(Domain.ErrorText.After("The copy couldn't be written.", error));
        }
    }

    /// <summary>
    /// The game journal: what changed in the save since its last restore point (the file as
    /// it was before PKForge last wrote it, or a snapshot). Null when either cannot be read;
    /// Since is null when the save has no restore point to compare with.
    /// </summary>
    public async Task<(BackupInfo? Since, IReadOnlyList<JournalFact> Facts)?> JournalAsync(SaveLibraryRow row)
    {
        var save = row.Entry.Save;
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId);
            var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.Span));
            if (SaveJournal.Baseline(await backups.ListAsync(), save.DocumentId, sha) is not { } since)
                return (null, []);
            var earlier = await backups.ReadAsync(since.BackupId);
            return await Task.Run(() =>
            {
                using var then = engine.OpenSession(earlier, save.EngineHint, save.Format);
                using var now = engine.OpenSession(bytes, save.EngineHint, save.Format);
                return ((BackupInfo?)since, SaveJournal.Diff(SaveJournal.Capture(then), SaveJournal.Capture(now), SpeciesName));
            });
        }
        catch (Exception error) when (error is not OutOfMemoryException) // a damaged save can fail in any way
        {
            AppLog.Warn("saves", $"Reading what changed in {save.FileName} failed: {error.Message}");
            return null;
        }
    }

    /// <summary>The other emulator file shapes this save can be written as, each converted or refused with a reason.</summary>
    public async Task<IReadOnlyList<(SaveContainer Target, SaveConversion Result)>> ConversionsAsync(SaveLibraryRow row)
    {
        var save = row.Entry.Save;
        try
        {
            var bytes = await files.ReadAsync(save.DocumentId);
            return await Task.Run(() => SaveContainerConversion.Options(bytes.Span, save.FileName, save.Generation));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Report(Domain.ErrorText.After("The save couldn't be read.", error));
            return [];
        }
    }

    /// <summary>Writes a conversion as a NEW file next to the original, which is never touched.</summary>
    public async Task WriteConversionAsync(SaveLibraryRow row, SaveConversion conversion)
    {
        if (conversion is not { Succeeded: true, FileName: { } fileName, Bytes: { } bytes }) return;
        try
        {
            var written = await folderFiles.WriteBesideAsync(row.Entry.Save.DocumentId, fileName, bytes);
            await picker.RescanAsync();
            await LoadAsync(keepStatus: true);
            Report($"Written as \"{written}\" next to {row.Entry.Save.FileName}.");
        }
        catch (NotSupportedException error)
        {
            Report($"{Domain.ErrorText.Plain(error)} Use Copy to a folder on the original instead.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Report(Domain.ErrorText.After("The new file couldn't be written.", error));
        }
    }

    /// <summary>Hides a save from Home, or puts it back. A backup copy put back stays there.</summary>
    public async Task SetOnShelfAsync(SaveLibraryRow row, bool onShelf)
    {
        var save = row.Entry.Save;
        var current = picker.Identities.Get(save.DocumentId) ?? new SaveIdentity(save.DocumentId);
        picker.Identities.Set(onShelf
            ? current with { Hidden = false, KeepShown = save.IsCopy }
            : current with { Hidden = true });
        await LoadAsync(keepStatus: true);
        Report(onShelf ? $"{save.GameLabel} is back on Home." : $"{save.GameLabel} is hidden from Home.");
    }
}
