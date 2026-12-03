using System.IO.Compression;
using GTAModManager.Core.Discover;
using GTAModManager.Core.Game;
using GTAModManager.Core.Inventory;

namespace GTAModManager.Core.Tests;

public sealed class ModSaveBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "modhub-mod-saves-" + Guid.NewGuid().ToString("N")
    );

    [Theory]
    [InlineData("Renamed Nitro", "scripts/N.O.S - Nitro Overdrive System.dll", "nos")]
    [InlineData("My dialogue tool", "SCRIPTS/QuickDialogueSystem.dll", "quick-dialogue-system")]
    [InlineData("Recorder archive", "scripts/T&P Recorder.dll", "traffic-player-recorder")]
    [InlineData("Old recorder archive", "scripts/TrafficDirector.dll", "traffic-player-recorder")]
    [InlineData("Trainer archive", "TrainerV.asi", "simple-trainer")]
    [InlineData("Trainer menu", "Menyoo.asi", "menyoo-2-0")]
    [InlineData("Racing mod", "scripts/AutosportRacingSystem/ARS.dll", "autosport-racing-system")]
    [InlineData("Unrelated map", "mods/update/x64/dlcpacks/Drive/dlc.rpf", null)]
    public void InstalledCardRecognizesTheModWithoutRelyingOnItsName(string name, string path, string? id)
    {
        var group = new ModGroup { Name = name, Kind = "Scripts" };
        group.Files.Add(new(path, 0, "", ModOrigin.External));
        Assert.Equal(id, ModSaveBackup.ForInstalledMod(group, DiscoverCatalog.LoadBuiltIn().Entries, null));
    }

    [Fact]
    public void InstalledCardUsesKnownCatalogIdOrLinkedPageForSharedMarker()
    {
        var catalog = DiscoverCatalog.LoadBuiltIn().Entries;
        var group = new ModGroup { Name = "My editor", Kind = "Scripts" };
        group.Files.Add(new("scripts/MapEditor.dll", 0, "", ModOrigin.ModHub));
        Assert.Null(ModSaveBackup.ForInstalledMod(group, catalog, null));
        Assert.Equal("andres-map-editor", ModSaveBackup.ForInstalledMod(group, catalog, "andres-map-editor"));
        group.Url = "https://www.gta5-mods.com/ru/scripts/map-editor?foo=bar";
        Assert.Equal("map-editor", ModSaveBackup.ForInstalledMod(group, catalog, null));
    }

    [Fact]
    public void ACombinedModCardDoesNotOfferAnotherModsSavesBasedOnItsLabel()
    {
        var catalog = DiscoverCatalog.LoadBuiltIn().Entries;
        var group = new ModGroup { Name = "Simple Trainer for GTA V", Kind = "Scripts" };
        Assert.Equal("simple-trainer", ModSaveBackup.ForInstalledMod(group, catalog, null));
        group.Files.Add(new("Menyoo.asi", 0, "", ModOrigin.ModHub));
        group.Files.Add(new("scripts/T&P Recorder.dll", 0, "", ModOrigin.ModHub));
        Assert.Null(ModSaveBackup.ForInstalledMod(group, catalog, null));
        Assert.Null(
            ModSaveBackup.ForInstalledMod(
                new ModGroup
                {
                    Name = group.Name,
                    Kind = group.Kind,
                    Builtin = true,
                },
                catalog,
                null
            )
        );
    }

    [Theory]
    [InlineData(
        "traffic-player-recorder",
        "scripts/T&P Recorder/Recordings/Director/Take.tprec",
        "scripts/T&P Recorder/Languages/custom.ini"
    )]
    [InlineData(
        "traffic-player-recorder",
        "scripts/TrafficDirector/Recordings/Old.tdrec",
        "scripts/TrafficDirector/Recordings/Debug.csv"
    )]
    [InlineData(
        "quick-dialogue-system",
        "scripts/Quick Dialogue System/subdir/Actors.qdsgroup.bak",
        "scripts/Quick Dialogue System/Languages/ru.xml"
    )]
    [InlineData(
        "nos",
        "scripts/N.O.S - Nitro Overdrive System/Vehicles.xml",
        "scripts/N.O.S - Nitro Overdrive System/Settings.ini"
    )]
    [InlineData("menyoo-2-0", "menyooStuff/Vehicle/Club/Car.xml", "menyooStuff/menyooConfig.ini")]
    [InlineData("scene-director", "SceneDirector_save.xml", "SceneDirectorStageLights_config.xml")]
    [InlineData(
        "autosport-racing-system",
        "scripts/AutosportRacingSystem/Tracks/Route.xml",
        "scripts/AutosportRacingSystem/Settings/Settings.ini"
    )]
    [InlineData("ghost-replay", "GhostReplay/Replays/MyLap.json", "GhostReplay/Replays/plugin.asi")]
    [InlineData("map-editor", "scripts/AutoloadMaps/MyMap.xml", "scripts/MapEditor/ObjectList.ini")]
    [InlineData("andres-map-editor", "scripts/MapEditor/UserMaps/MyMap.xml", "scripts/MapEditor/Settings.xml")]
    public void ArchiveOnlyCopiesTheCardSaveFiles(string id, string save, string ignored)
    {
        var game = Game();
        Put(game.Root, save, "saved progress");
        Put(game.Root, ignored, "ordinary mod file");
        var result = ModSaveBackup.Create(game, id, _root, Path.Combine(_root, "Roaming"));
        Assert.NotNull(result);
        Assert.Equal(1, result.Files);
        using var archive = ZipFile.OpenRead(result.Path);
        var entry = Assert.Single(archive.Entries);
        Assert.Equal("GTA V/" + save, entry.FullName);
        using var reader = new StreamReader(entry.Open());
        Assert.Equal("saved progress", reader.ReadToEnd());
    }

    [Fact]
    public void TrainerUsesCurrentEditionAndRetainsItsSeparatePresets()
    {
        var game = Game(enhanced: true);
        string roaming = Path.Combine(_root, "Roaming");
        Put(game.Root, "TrainerV.ini", "legacy or original example");
        Put(roaming, "TrainerV/Legacy/TrainerV.ini", "another edition");
        Put(roaming, "TrainerV/Enhanced/TrainerV.ini", "active profile");
        Put(roaming, "TrainerV/Enhanced/objects4.ini", "objects");
        Put(roaming, "TrainerV/Enhanced/weapons20.ini", "weapons");
        Put(roaming, "TrainerV/Enhanced/custom.ini", "unrelated");
        var result = ModSaveBackup.Create(game, "simple-trainer", _root, roaming);
        Assert.NotNull(result);
        using var archive = ZipFile.OpenRead(result.Path);
        Assert.Equal(
            new[]
            {
                "AppData/Roaming/TrainerV/Enhanced/objects4.ini",
                "AppData/Roaming/TrainerV/Enhanced/trainerv.ini",
                "AppData/Roaming/TrainerV/Enhanced/weapons20.ini",
            },
            archive.Entries.Select(e => e.FullName)
        );
    }

    [Fact]
    public void TrainerFollowsItsDocumentedGameRootRedirect()
    {
        var game = Game();
        string roaming = Path.Combine(_root, "Roaming");
        Put(game.Root, "TrainerV.ini", "saved profile");
        Put(game.Root, "objects.ini", "saved objects");
        Put(
            roaming,
            "TrainerV/Legacy/TrainerV.ini",
            $"[Defaults]\nIniLocation=\"{Path.Combine(game.Root, "TrainerV.ini")}\""
        );
        var result = ModSaveBackup.Create(game, "simple-trainer", _root, roaming);
        Assert.NotNull(result);
        using var archive = ZipFile.OpenRead(result.Path);
        Assert.Equal(new[] { "GTA V/objects.ini", "GTA V/trainerv.ini" }, archive.Entries.Select(e => e.FullName));
    }

    [Fact]
    public void MapEditorFindsLooseMapsWithoutCollectingOtherXmlFiles()
    {
        var game = Game();
        Put(game.Root, "My scene.xml", "<Map><Objects /></Map>");
        Put(game.Root, "scripts/settings.xml", "<Settings />");
        var result = ModSaveBackup.Create(game, "map-editor", _root);
        Assert.NotNull(result);
        using var archive = ZipFile.OpenRead(result.Path);
        Assert.Equal("GTA V/My scene.xml", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public void NoSaveFilesProducesNoArchive()
    {
        var game = Game();
        Put(game.Root, "scripts/T&P Recorder.dll", "mod file");
        Assert.True(ModSaveBackup.Supports("traffic-player-recorder"));
        Assert.False(ModSaveBackup.Supports("trafficx-custom"));
        Assert.Null(ModSaveBackup.Create(game, "traffic-player-recorder", _root));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public void AReadFailureLeavesNoFinalOrPartialArchiveAndCanBeRetried()
    {
        var game = Game();
        const string save = "scripts/T&P Recorder/Recordings/Take.tprec";
        Put(game.Root, save, "saved progress");
        using (
            var locked = new FileStream(Path.Combine(game.Root, save), FileMode.Open, FileAccess.Read, FileShare.None)
        )
        {
            Assert.ThrowsAny<IOException>(() => ModSaveBackup.Create(game, "traffic-player-recorder", _root));
            Assert.Empty(Directory.GetFiles(_root));
        }
        Assert.NotNull(ModSaveBackup.Create(game, "traffic-player-recorder", _root));
    }

    private GameInstall Game(bool enhanced = false)
    {
        string folder = Path.Combine(_root, "Game");
        Put(folder, enhanced ? "GTA5_Enhanced.exe" : "GTA5.exe", "stub");
        return GameInstall.Open(folder);
    }

    private static void Put(string root, string relative, string text)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
