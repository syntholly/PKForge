using PKForge.Domain;
using PKHeX.Core;

namespace PKForge.Engine;

/// <summary>Maps a game's own TM/HM/TR item names to PKHeX's pinned move tables.</summary>
public static class MachineMoveService
{
    private static readonly object BankGate = new();
    private static readonly Dictionary<(string Key, string Origin), MachineMoveInfo?> BankCache = [];
    private static readonly Dictionary<GameVersion, SaveFile> BankSaves = [];

    /// <summary>The move a machine bank entry represents. The item's saved origin selects
    /// version-specific tables where games in one generation differ.</summary>
    public static MachineMoveInfo? ForBank(string key, string? origin = null)
    {
        if (!ItemBankKeys.IsMachineKey(key) || ItemBankKeys.MachineName(key) is not { } machine
            || ItemBankKeys.MachineFamily(key) is not { } family
            || !Enum.TryParse<EntityContext>(family, out var context)) return null;

        var source = (origin ?? string.Empty).Replace(" (made)", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
        var cacheKey = (key, source);
        lock (BankGate)
            if (BankCache.TryGetValue(cacheKey, out var cached)) return cached;

        MachineMoveInfo? result = null;
        try
        {
            var version = VersionOf(context, source, machine);
            if (version is { } exact)
            {
                var save = BankSave(exact);
                result = ForMachine(save, machine);
            }
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or InvalidOperationException or IndexOutOfRangeException)
        {
            // A ROM hack or a context without item machines has no safe vanilla mapping.
        }

        lock (BankGate) BankCache[cacheKey] = result;
        return result;
    }

    private static SaveFile BankSave(GameVersion version)
    {
        lock (BankGate)
        {
            if (BankSaves.TryGetValue(version, out var cached)) return cached;
            var save = BlankSaveFile.Get(version, "PKForge", LanguageID.English);
            BankSaves[version] = save;
            return save;
        }
    }

    internal static MachineMoveInfo? ForSave(SaveFile save, int itemId)
    {
        if (itemId <= 0) return null;
        var names = GameInfo.GetStrings("en").GetItemStrings(save.Context, save.Version);
        if ((uint)itemId >= (uint)names.Length || string.IsNullOrWhiteSpace(names[itemId])) return null;
        return ForMachine(save, names[itemId]);
    }

    private static MachineMoveInfo? ForMachine(SaveFile save, string name)
    {
        if (!TryNumber(name, out var prefix, out var number)) return null;
        var move = MoveId(save.Context, save.Version, prefix, number);
        if (move is not > 0) return null;
        var names = GameInfo.GetStrings("en").movelist;
        if ((uint)move.Value >= (uint)names.Length || string.IsNullOrWhiteSpace(names[move.Value])) return null;
        return new MachineMoveInfo(name.Trim().ToUpperInvariant(), names[move.Value], MoveFacts.Of(save, move.Value));
    }

    private static bool TryNumber(string name, out string prefix, out int number)
    {
        var text = string.Concat(name.Where(char.IsAsciiLetterOrDigit));
        prefix = text.Length >= 2 ? text[..2].ToUpperInvariant() : string.Empty;
        number = 0;
        return prefix is "TM" or "HM" or "TR"
            && int.TryParse(text.AsSpan(2), out number);
    }

    private static int? MoveId(EntityContext context, GameVersion version, string prefix, int number)
    {
        if (number < 0) return null;
        switch (context)
        {
            case EntityContext.Gen1:
                if (prefix == "TM" && In(number, 1, 50)) return PersonalInfo1.MachineMoves[number - 1];
                if (prefix == "HM" && In(number, 1, 5)) return PersonalInfo1.MachineMoves[49 + number];
                break;
            case EntityContext.Gen2:
                if (prefix == "TM" && In(number, 1, 50)) return PersonalInfo2.MachineMoves[number - 1];
                if (prefix == "HM" && In(number, 1, 7)) return PersonalInfo2.MachineMoves[49 + number];
                break;
            case EntityContext.Gen3:
                if (prefix == "TM" && In(number, 1, 50)) return PersonalInfo3.MachineMovesTechnical[number - 1];
                if (prefix == "HM" && In(number, 1, 8)) return PersonalInfo3.MachineMovesHidden[number - 1];
                break;
            case EntityContext.Gen4:
                if (prefix == "TM" && In(number, 1, 92)) return PersonalInfo4.MachineMovesTechnical[number - 1];
                if (prefix == "HM" && In(number, 1, 8))
                    return (version is GameVersion.HG or GameVersion.SS or GameVersion.HGSS
                        ? PersonalInfo4.MachineMovesHiddenHGSS
                        : PersonalInfo4.MachineMovesHiddenDPPt)[number - 1];
                break;
            case EntityContext.Gen5:
                if (prefix == "TM" && In(number, 1, 95)) return PersonalInfo5BW.MachineMoves[number - 1];
                if (prefix == "HM" && In(number, 1, 6)) return PersonalInfo5BW.MachineMoves[94 + number];
                break;
            case EntityContext.Gen6:
                var gen6 = version is GameVersion.OR or GameVersion.AS or GameVersion.ORAS
                    ? LearnSource6AO.MachineMoves
                    : LearnSource6XY.MachineMoves;
                if (prefix == "TM" && In(number, 1, 100)) return gen6[number - 1];
                if (prefix == "HM" && In(number, 1, (version is GameVersion.OR or GameVersion.AS or GameVersion.ORAS) ? 7 : 5))
                    return gen6[99 + number];
                break;
            case EntityContext.Gen7:
                if (prefix == "TM" && In(number, 1, 100)) return PersonalInfo7.MachineMoves[number - 1];
                break;
            case EntityContext.Gen7b:
                if (prefix == "TM" && In(number, 1, 60)) return LearnSource7GG.MachineMoves[number - 1];
                break;
            case EntityContext.Gen8:
                if (prefix == "TM" && In(number, 1, 100)) return PersonalInfo8SWSH.MachineMovesTechnical[number - 1];
                if (prefix == "TR" && In(number, 1, 100)) return PersonalInfo8SWSH.MachineMovesRecord[number - 1];
                break;
            case EntityContext.Gen8b:
                // BDSP calls the old HM slots TM93-TM100 in the bag.
                if (prefix == "TM" && In(number, 1, 100)) return PersonalInfo8BDSP.MachineMoves[number - 1];
                break;
            case EntityContext.Gen9:
                // Scarlet/Violet has an unused TM00 at table index 0; TM001 begins at index 1.
                if (prefix == "TM" && In(number, 0, 229)) return PersonalInfo9SV.MachineMoves[number];
                break;
            case EntityContext.Gen9a:
                // Z-A's first listed item, TM001, maps to table index 0.
                if (prefix == "TM" && In(number, 1, 160)) return PersonalInfo9ZA.MachineMoves[number - 1];
                break;
        }
        return null;
    }

    private static bool In(int value, int first, int last) => value >= first && value <= last;

    private static GameVersion? VersionOf(EntityContext context, string origin, string machine)
    {
        if (Enum.TryParse<GameVersion>(origin, true, out var exact) && exact.Context == context)
            return exact;
        if (origin.Length > 0)
        {
            var normalized = Normalize(origin);
            var matches = Enum.GetValues<GameVersion>()
                .Where(version => version.IsValidSavedVersion() && version.Context == context)
                .Select(version => (Version: version, Display: Normalize(GameInfo.GetVersionName(version)), Code: Normalize(version.ToString())))
                .OrderByDescending(candidate => Math.Max(candidate.Display.Length, candidate.Code.Length));
            foreach (var candidate in matches)
                if (candidate.Display.Length > 0 && normalized.Contains(candidate.Display, StringComparison.Ordinal)
                    || candidate.Code.Length > 1 && normalized.Contains(candidate.Code, StringComparison.Ordinal))
                    return candidate.Version;
        }

        // X/Y and OR/AS do not share every machine move. An older entry with no identifiable
        // source game must not borrow Alpha Sapphire's table and present it as certain.
        if (context == EntityContext.Gen6) return null;

        // Gen 4 HM05 is Defog in Diamond/Pearl/Platinum and Whirlpool in HeartGold/SoulSilver.
        // Older bank entries may have no source game, so don't infer this one from the generation.
        if (context == EntityContext.Gen4
            && TryNumber(machine, out var prefix, out var number)
            && prefix == "HM" && number == 5) return null;

        try { return context.GetSingleGameVersion(); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static string Normalize(string value) =>
        string.Concat(value.Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
}
