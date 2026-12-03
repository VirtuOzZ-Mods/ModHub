using System.IO.Compression;
using System.Xml;
using GTAModManager.Core.Game;
using GTAModManager.Core.Inventory;
using GTAModManager.Core.Keybinds;

namespace GTAModManager.Core.Discover;

public sealed record ModSaveBackupResult(string Path, int Files);

/// <summary>Copies known mod save files into a standalone zip with their original relative paths.</summary>
public static class ModSaveBackup
{
    private const string TrainerId = "simple-trainer";
    private const string GameArea = "GTA V";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly EnumerationOptions SaveEnumeration = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
    };

    private sealed record FolderRule(string Path, params string[] Suffixes);

    // Only save locations and formats verified in the mods' documentation or sources belong here.
    private static readonly IReadOnlyDictionary<string, FolderRule[]> Folders = new Dictionary<string, FolderRule[]>(
        StringComparer.Ordinal
    )
    {
        ["traffic-player-recorder"] =
        [
            new("scripts/T&P Recorder/Recordings", ".tprec", ".tdrec"),
            new("scripts/TrafficDirector/Recordings", ".tdrec", ".tprec"),
        ],
        ["quick-dialogue-system"] =
        [
            new(
                "scripts/Quick Dialogue System",
                ".qdsactor",
                ".qdsgroup",
                ".qdsscene",
                ".qdsdialogue",
                ".qdsactor.bak",
                ".qdsgroup.bak",
                ".qdsscene.bak",
                ".qdsdialogue.bak"
            ),
        ],
        ["menyoo-2-0"] =
        [
            new("menyooStuff/Vehicle", ".xml"),
            new("menyooStuff/Outfit", ".xml"),
            new("menyooStuff/Spooner", ".xml", ".sp00n"),
            new("menyooStuff/WeaponsLoadout", ".xml"),
        ],
        ["map-editor"] = [new("scripts/AutoloadMaps", ".xml", ".ini")],
        ["andres-map-editor"] = [new("scripts/MapEditor/UserMaps", ".xml"), new("scripts/AutoloadMaps", ".xml")],
        ["autosport-racing-system"] = [new("scripts/AutosportRacingSystem/Tracks", ".xml")],
        ["ghost-replay"] = [new("GhostReplay/Replays"), new("GhostReplay/Tracks")],
    };

    private static readonly IReadOnlyDictionary<string, string[]> Files = new Dictionary<string, string[]>(
        StringComparer.Ordinal
    )
    {
        ["nos"] =
        [
            "scripts/N.O.S - Nitro Overdrive System/Vehicles.xml",
            "scripts/N.O.S - Nitro Overdrive System/Vehicles.xml.bak",
        ],
        ["scene-director"] = ["SceneDirector_save.xml", "SceneDirectorStageLights_save.xml"],
    };

    private static readonly string[] TrainerPresets =
    [
        KeybindSwitches.TrainerIni,
        "objects.ini",
        "arcademachines.ini",
        .. Enumerable.Range(1, 4).Select(i => $"objects{i}.ini"),
        .. Enumerable.Range(1, 20).Select(i => $"weapons{i}.ini"),
    ];

    public static bool Supports(string id) => id == TrainerId || Folders.ContainsKey(id) || Files.ContainsKey(id);

    private static readonly IReadOnlyDictionary<string, string> AdditionalMarkers = new Dictionary<string, string>(
        Paths
    )
    {
        [@"scripts\QuickDialogueSystem.dll"] = "quick-dialogue-system",
        [@"scripts\TrafficDirector.dll"] = "traffic-player-recorder",
        ["SceneDirector.asi"] = "scene-director",
    };

    /// <summary>Identifies a save format from an installed card's catalog record, marker files or page.</summary>
    public static string? ForInstalledMod(ModGroup group, IReadOnlyList<CatalogEntry> catalog, string? recordedId)
    {
        if (group.Builtin)
            return null;
        if (recordedId is not null && catalog.Any(entry => entry.Id == recordedId))
            return Supports(recordedId) ? recordedId : null;

        var files = group.Files.Select(f => f.Rel.Replace('/', '\\')).ToHashSet(Paths);
        var matches = catalog
            .Where(entry => entry.Detect.Any(rule => files.Contains(rule.Split('|')[0].Trim().Replace('/', '\\'))))
            .Select(entry => entry.Id)
            .Concat(files.Select(path => AdditionalMarkers.GetValueOrDefault(path)).OfType<string>())
            .ToHashSet(StringComparer.Ordinal);
        if (matches.Count == 1)
        {
            string id = matches.Single();
            return Supports(id) ? id : null;
        }

        string? url = CustomCards.Normalize(group.Url) ?? ModPages.FromCatalog(catalog, group.Name);
        if (url is not null && catalog.FirstOrDefault(entry => CustomCards.Normalize(entry.Url) == url) is { } linked)
            if (Supports(linked.Id) && (matches.Count == 0 || matches.Contains(linked.Id)))
                return linked.Id;
        return null;
    }

    public static ModSaveBackupResult? Create(
        GameInstall game,
        string id,
        string destination,
        string? roamingDirectory = null
    )
    {
        if (!Supports(id))
            throw new ArgumentException("Unknown mod save format.", nameof(id));

        var sources = new Dictionary<string, string>(Paths);
        if (Folders.TryGetValue(id, out var rules))
            foreach (var rule in rules)
            {
                if (ExistingPath(game.Root, rule.Path) is not { } directory || !Directory.Exists(directory))
                    continue;
                foreach (string path in Directory.EnumerateFiles(directory, "*", SaveEnumeration))
                    if (MatchesSave(path, rule))
                        sources.TryAdd(EntryPath(GameArea, Path.GetRelativePath(game.Root, path)), path);
            }
        if (Files.TryGetValue(id, out var files))
            AddFiles(sources, game.Root, GameArea, files);
        if (id == "map-editor")
            AddLooseMaps(sources, game.Root);
        if (id == TrainerId)
            AddTrainerFiles(sources, game, KeybindSwitches.TrainerRoamingDirectory(roamingDirectory));
        if (sources.Count == 0)
            return null;

        string filename = $"{id}-{game.Edition}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        string pathToZip = Path.Combine(Path.GetFullPath(destination), filename + ".zip");
        string pending = pathToZip + ".part";
        bool ownsPending = false;
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsPending = true;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
                foreach (var (entry, source) in sources.OrderBy(pair => pair.Key, Paths))
                    archive.CreateEntryFromFile(source, entry, CompressionLevel.Fastest);
            }
            File.Move(pending, pathToZip);
        }
        finally
        {
            if (ownsPending)
                File.Delete(pending);
        }
        return new(pathToZip, sources.Count);
    }

    private static void AddTrainerFiles(Dictionary<string, string> sources, GameInstall game, string roaming)
    {
        string editionFolder = $"TrainerV/{game.Edition}";
        string? profile = string.IsNullOrWhiteSpace(roaming)
            ? null
            : ExistingPath(roaming, $"{editionFolder}/{KeybindSwitches.TrainerIni}");
        if (profile is null || !File.Exists(profile))
        {
            AddFiles(sources, game.Root, GameArea, TrainerPresets);
            return;
        }

        if (new FileInfo(profile).Length > KeybindScanner.MaxFileSize)
            throw new IOException($"TrainerV.ini: {profile}");
        var (text, _) = KeybindScanner.DecodeText(File.ReadAllBytes(profile));
        string? redirect = IniDocument
            .Parse(text)
            .Values.FirstOrDefault(v => Paths.Equals(v.Section, "Defaults") && Paths.Equals(v.Key, "IniLocation"))
            ?.Value.Trim('"');
        if (Paths.Equals(redirect?.Replace('/', '\\'), Path.Combine(game.Root, KeybindSwitches.TrainerIni)))
        {
            AddFiles(sources, game.Root, GameArea, TrainerPresets);
            return;
        }

        AddFiles(sources, roaming, "AppData/Roaming", TrainerPresets.Select(name => $"{editionFolder}/{name}"));
    }

    private static bool MatchesSave(string path, FolderRule rule) =>
        rule.Suffixes.Length != 0
            ? rule.Suffixes.Any(suffix => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            // Ghost Replay documents two dedicated data folders and has multiple generations of its replay format.
            : Path.GetExtension(path).ToLowerInvariant()
                is not (".exe" or ".dll" or ".asi" or ".log" or ".tmp" or ".part");

    private static void AddFiles(
        Dictionary<string, string> sources,
        string root,
        string area,
        IEnumerable<string> files
    )
    {
        foreach (string relative in files)
            if (ExistingPath(root, relative) is { } path && File.Exists(path))
                sources.TryAdd(EntryPath(area, relative), path);
    }

    private static void AddLooseMaps(Dictionary<string, string> sources, string root)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        foreach (string directory in new[] { root, ExistingPath(root, "scripts") }.OfType<string>())
        {
            if (!Directory.Exists(directory))
                continue;
            foreach (string path in Directory.EnumerateFiles(directory, "*.xml", options))
                if (IsMapXml(path))
                    sources.TryAdd(EntryPath(GameArea, Path.GetRelativePath(root, path)), path);
        }
    }

    private static bool IsMapXml(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = XmlReader.Create(
                stream,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit }
            );
            return reader.MoveToContent() == XmlNodeType.Element && reader.Name == "Map";
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static string EntryPath(string area, string relative) => area + "/" + relative.Replace('\\', '/');

    private static string? ExistingPath(string root, string relative)
    {
        string path = root;
        foreach (string part in relative.Split('/'))
        {
            path = Path.Combine(path, part);
            if (!Path.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                return null;
        }
        return path;
    }
}
