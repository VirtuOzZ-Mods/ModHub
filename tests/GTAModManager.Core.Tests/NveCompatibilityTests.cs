using System.Text;
using System.Xml.Linq;
using GTAModManager.Core.Game;
using GTAModManager.Core.Installation;
using GTAModManager.Core.Inventory;
using GTAModManager.Core.Library;
using GTAModManager.Core.Mods;
using GTAModManager.Core.NaturalVision;
using GTAModManager.Core.Oiv;
using GTAModManager.Core.Transactions;

namespace GTAModManager.Core.Tests;

public sealed partial class OnigiriOverlayTests
{
    [Fact]
    public void Full_backup_keeps_suite_metadata_caches_and_trainer_setting_and_verifies_payload()
    {
        var source = OpenGame();
        var tx = InstallProfile();
        foreach (string product in new[] { "nve", "lcpp" })
        {
            var suite = new NveState
            {
                Edition = source.Edition.ToString(),
                GameRoot = Game,
                Product = product,
                BackupRoot = Lib.Root,
                Phase = "Installed",
                CacheFolder = product,
                Components =
                [
                    new()
                    {
                        Active = true,
                        TransactionId = tx,
                        CacheFile = "component.oiv",
                        Component = new("core", "component.oiv", "Core", "", "", "Core", 0, true, 4),
                    },
                ],
            };
            Directory.CreateDirectory(NveStore.CacheDirectory(suite));
            File.WriteAllText(NveStore.Cache(suite, "component.oiv"), product);
            new NveStore(source).Save(suite);
        }
        File.WriteAllText(Path.Combine(Game, "TrainerV.asi"), "MZ trainer");
        var roaming = Path.Combine(_root, "source-roaming");
        const string trainer = "[Defaults]\r\nKeyBindingsDisabled=1\r\n[KeyBindings]\r\nMenuKey=114\r\n";
        var profile = Path.Combine(roaming, "TrainerV", "Enhanced", "trainerv.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
        File.WriteAllText(profile, trainer);
        var copy = ModSnapshot.Save(source, Lib, Path.Combine(_root, "snapshots"), roamingDirectory: roaming);
        var manifestPath = Path.Combine(copy.Folder, ModSnapshot.ManifestName);
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath))!;
        manifest["Build"] = "1.2.3.4";
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var target = Path.Combine(_root, "Reinstalled Enhanced");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "GTA5_Enhanced.exe"), "another build");
        var game = GameInstall.Open(target);
        game.RunningCheckOverride = () => false;
        var library = BackupLibrary.Create(Path.Combine(_root, "restore-library"), 1L << 30);
        var newRoaming = Path.Combine(_root, "target-roaming");
        var targetProfile = Path.Combine(newRoaming, "TrainerV", "Enhanced", "trainerv.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(targetProfile)!);
        var previous = trainer.Replace("KeyBindingsDisabled=1", "KeyBindingsDisabled=0");
        File.WriteAllText(targetProfile, previous);
        var sourceFile = Path.Combine(copy.Folder, "Game", "TrainerV.asi");
        File.WriteAllText(sourceFile, "damaged");
        Assert.Throws<IOException>(() => ModSnapshot.Restore(game, library, copy.Folder, roamingDirectory: newRoaming));
        Assert.False(File.Exists(Path.Combine(target, "TrainerV.asi")));
        Assert.Equal(previous, File.ReadAllText(targetProfile));
        File.WriteAllText(sourceFile, "MZ trainer");
        var result = ModSnapshot.Restore(game, library, copy.Folder, roamingDirectory: newRoaming);
        Assert.True(result.State == TxState.Completed, result.Message);
        Assert.Equal(trainer, File.ReadAllText(Path.Combine(newRoaming, "TrainerV", "Enhanced", "trainerv.ini")));
        var suites = new NveStore(game).Active();
        Assert.Equal(new[] { "lcpp", "nve" }, suites.Select(s => s.Product).Order());
        foreach (var suite in suites)
        {
            Assert.Equal(target, suite.GameRoot);
            Assert.Equal(suite.Product, File.ReadAllText(NveStore.Cache(suite, "component.oiv")));
            Assert.NotEqual(tx, suite.Components.Single().TransactionId);
            Assert.NotNull(game.CreateEngine().LoadJournal(suite.Components.Single().TransactionId!));
        }
        Assert.Equal(TxState.Undone, ModSnapshot.UndoRestore(game, result.Id, newRoaming).State);
        Assert.Equal(previous, File.ReadAllText(targetProfile));
        Assert.Empty(new NveStore(game).Active());
    }

    [Fact]
    public void Full_backup_restores_game_files_and_retains_individual_mod_removal()
    {
        var source = OpenGame();
        Directory.Delete(Path.Combine(Game, "onigiri"), true);
        InstallAddon();
        InstallPackage("""<add source="file">scripts\Keep.asi</add>""", new() { ["file"] = "MZ keep"u8.ToArray() });
        File.WriteAllText(Path.Combine(Game, "unrelated.txt"), "do not copy");
        var copy = ModSnapshot.Save(source, Lib, Path.Combine(_root, "snapshots"));
        var target = Path.Combine(_root, "Reinstalled Enhanced");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "GTA5_Enhanced.exe"), "another build");
        var game = GameInstall.Open(target);
        game.RunningCheckOverride = () => false;
        var library = BackupLibrary.Create(Path.Combine(_root, "restore-library"), 1L << 30);
        var result = ModSnapshot.Restore(game, library, copy.Folder);
        Assert.True(result.State == TxState.Completed, result.Message);
        Assert.False(File.Exists(Path.Combine(target, "unrelated.txt")));
        Assert.Equal("MZ keep", File.ReadAllText(Path.Combine(target, "scripts", "Keep.asi")));
        var pack = Path.Combine(target, "mods", "update", "x64", "dlcpacks", "nos_overdrive", "dlc.rpf");
        Assert.True(File.Exists(pack));
        var restored = game.CreateEngine()
            .History()
            .Single(j =>
                j.TargetRoot == target
                && j.Title != ModSnapshot.HistoryTitle
                && j.Ops.Any(o => o.Rel.EndsWith("nos_overdrive\\dlc.rpf"))
            );
        Assert.Equal(TxState.Undone, new OivInstaller(game).Undo(restored.Id, library).State);
        Assert.False(File.Exists(pack));
        Assert.True(File.Exists(Path.Combine(target, "scripts", "Keep.asi")));
    }

    [Theory]
    [InlineData(XmlDocumentKind.GameConfig)]
    [InlineData(XmlDocumentKind.DlcList)]
    public void Stock_document_replaces_only_selected_xml_and_can_be_undone(XmlDocumentKind kind)
    {
        var game = OpenGame();
        var original = Path.Combine(Game, "update", "update.rpf");
        Directory.CreateDirectory(Path.GetDirectoryName(original)!);
        File.Copy(Path.Combine(Game, "mods", "update", "update.rpf"), original);
        InstallProfile();
        InstallAddon();
        var workspace = new RpfWorkspace(game);
        const string config = @"common\data\gameconfig.xml";
        const string dlc = @"common\data\dlclist.xml";
        string inner = kind == XmlDocumentKind.GameConfig ? config : dlc;
        string other = kind == XmlDocumentKind.GameConfig ? dlc : config;
        var before = workspace.Read(workspace.WorkingUpdate, inner);
        var otherBefore = workspace.Read(workspace.WorkingUpdate, other);
        var overlayBefore = Onigiri(Path.GetFileName(inner));
        var stock = workspace.Read(RpfWorkspace.Update, inner);
        var installer = new OivInstaller(game);
        using var plan = workspace.PrepareStockDocument(kind);
        Assert.Empty(plan.Errors);
        var result = installer.Install(plan, Lib);
        Assert.True(result.State == TxState.Completed, result.Message);
        Assert.Equal(stock, workspace.Read(workspace.WorkingUpdate, inner));
        Assert.Equal(stock, Encoding.UTF8.GetBytes(Onigiri(Path.GetFileName(inner))));
        Assert.Equal(otherBefore, workspace.Read(workspace.WorkingUpdate, other));
        Assert.Equal(TxState.Undone, installer.Undo(result.Id, Lib).State);
        Assert.Equal(before, workspace.Read(workspace.WorkingUpdate, inner));
        Assert.Equal(overlayBefore, Onigiri(Path.GetFileName(inner)));
    }

    private string InstallPackage(string content, Dictionary<string, byte[]> files, bool nve = false)
    {
        using var pkg = OivPackage.Open(MakeOiv(content, files));
        using var plan = new OivInstaller(OpenGame()).Prepare("compat test", pkg.Ops, pkg, naturalVision: nve);
        Assert.Empty(plan.Errors);
        var result = new OivInstaller(OpenGame()).Install(plan, Lib);
        Assert.Equal(TxState.Completed, result.State);
        return result.Id;
    }

    private string InstallProfile(int value = 500)
    {
        return InstallPackage(
            """
            <add source="dlc.xml">onigiri\common\data\dlclist.xml</add>
            <add source="config.xml">onigiri\common\data\gameconfig.xml</add>
            <add source="asi">onigiri.asi</add>
            <add source="nve">NVE.asi</add>
            """,
            new()
            {
                ["dlc.xml"] = Encoding.UTF8.GetBytes(OnigiriDlcList),
                ["config.xml"] = Encoding.UTF8.GetBytes(GameConfig(value)),
                ["asi"] = "MZ fake"u8.ToArray(),
                ["nve"] = "MZ nve"u8.ToArray(),
            },
            true
        );
    }

    private string InstallAddon() => InstallPackage(NosLike, new() { ["dlc.rpf"] = DlcRpf() });

    private int Pool() =>
        int.Parse(
            XDocument
                .Parse(Onigiri("gameconfig.xml"))
                .Descendants("Item")
                .First(e => e.Element("PoolName")?.Value == "PtFxAssetStore")
                .Element("PoolSize")!
                .Attribute("value")!
                .Value
        );

    [Fact]
    public void Profile_DoesNotImportUnrelatedHistoricalPools()
    {
        WriteUpdate(UpdateDlcList, GameConfig(15000));
        InstallProfile();
        Assert.Equal(500, Pool());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProfileAndAddon_BothOrdersPreserveExplicitRequirementAndCanonicalPack(bool addonFirst)
    {
        Directory.Delete(Path.Combine(Game, "onigiri"), true);
        if (addonFirst)
        {
            InstallAddon();
            InstallProfile();
        }
        else
        {
            InstallProfile();
            InstallAddon();
        }
        Assert.Equal(800, Pool());
        Assert.Contains("dlcpacks:/nos_overdrive/", Onigiri("dlclist.xml"));
        Assert.True(File.Exists(Path.Combine(Game, "mods/update/x64/dlcpacks/nos_overdrive/dlc.rpf")));
        Assert.True(File.Exists(Path.Combine(Game, "onigiri/dlcpacks/nos_overdrive/dlc.rpf")));
    }

    [Fact]
    public void AddonRemoval_AfterProfileRestoresProfileValues()
    {
        Directory.Delete(Path.Combine(Game, "onigiri"), true);
        var addon = InstallAddon();
        InstallProfile();
        var result = new OivInstaller(OpenGame()).Undo(addon, Lib);
        Assert.Equal(TxState.Undone, result.State);
        Assert.Equal(500, Pool());
        Assert.DoesNotContain("nos_overdrive", Onigiri("dlclist.xml"));
        Assert.False(File.Exists(Path.Combine(Game, "onigiri/dlcpacks/nos_overdrive/dlc.rpf")));
    }

    [Fact]
    public void ProfileRemoval_LeavesAddonUsableAndThenRemovable()
    {
        Directory.Delete(Path.Combine(Game, "onigiri"), true);
        var profile = InstallProfile();
        var addon = InstallAddon();
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(profile, Lib).State);
        Assert.True(File.Exists(Path.Combine(Game, "mods/update/x64/dlcpacks/nos_overdrive/dlc.rpf")));
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(addon, Lib).State);
    }

    [Fact]
    public void ForeignSharedXmlChange_RejectsWholeRemoval()
    {
        var addon = InstallAddon();
        File.AppendAllText(Path.Combine(Game, "onigiri/common/data/gameconfig.xml"), "<!-- foreign -->");
        Assert.Equal(TxState.Rejected, new OivInstaller(OpenGame()).Undo(addon, Lib).State);
        Assert.True(File.Exists(Path.Combine(Game, "mods/update/x64/dlcpacks/nos_overdrive/dlc.rpf")));
    }

    [Fact]
    public void Profile_OrdersHeapPluginInSameTransaction_AndUndoRestoresName()
    {
        File.WriteAllText(Path.Combine(Game, "HeapAdjuster.asi"), "MZ heap");
        File.WriteAllText(Path.Combine(Game, "HeapAdjuster.ini"), "[HEAP_SETTINGS]\nHEAP_SIZE=1024");
        var profile = InstallProfile();
        Assert.False(File.Exists(Path.Combine(Game, "HeapAdjuster.asi")));
        Assert.True(File.Exists(Path.Combine(Game, "ZHeapAdjuster.asi")));
        Assert.True(GTAModManager.Core.Installation.AdjusterComponents.Present(OpenGame(), "heap"));
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(profile, Lib).State);
        Assert.True(File.Exists(Path.Combine(Game, "HeapAdjuster.asi")));
        Assert.False(File.Exists(Path.Combine(Game, "ZHeapAdjuster.asi")));
    }

    [Fact]
    public void SharedRequirements_DeletingLowerRequirementKeepsHigherAndThenRestoresBase()
    {
        InstallProfile();
        var first = InstallAddon();
        var second = InstallPackage(
            NosLike.Replace("nos_overdrive", "another").Replace("800", "1200"),
            new() { ["dlc.rpf"] = DlcRpf() }
        );
        Assert.Equal(1200, Pool());
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(first, Lib).State);
        Assert.Equal(1200, Pool());
        Assert.Contains("another", Onigiri("dlclist.xml"));
        Assert.DoesNotContain("nos_overdrive", Onigiri("dlclist.xml"));
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(second, Lib).State);
        Assert.Equal(500, Pool());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void WholeConfigReplacement_UsesInputVerbatimAndRestoresPreviousConfig(bool onigiri, bool looseXml)
    {
        File.WriteAllText(Path.Combine(Game, "version.dll"), "MZ loader");
        if (onigiri)
            InstallProfile();
        else
            Directory.Delete(Path.Combine(Game, "onigiri"), true);
        InstallAddon();

        var game = OpenGame();
        var installer = new OivInstaller(game);
        var workspace = new RpfWorkspace(game);
        const string configPath = @"common\data\gameconfig.xml";
        const string dlcPath = @"common\data\dlclist.xml";
        var before = workspace.Read(workspace.WorkingUpdate, configPath);
        var dlcList = workspace.Read(workspace.WorkingUpdate, dlcPath);
        var overlayBefore = onigiri ? Onigiri("gameconfig.xml") : null;
        var replacement = GameConfig(300).Replace("<PoolName>Other</PoolName>", "<PoolName>ReplacementOnly</PoolName>");
        var bytes = Encoding.UTF8.GetBytes(replacement);
        TxResult result;
        if (looseXml)
        {
            var path = Path.Combine(_root, "gameconfig.xml");
            File.WriteAllBytes(path, bytes);
            result = InstallationService.Execute(
                game,
                new()
                {
                    Source = path,
                    ConfirmUnverified = true,
                    ConfirmOverwrite = true,
                },
                Lib
            );
        }
        else
        {
            using var pkg = OivPackage.Open(
                MakeOiv(
                    """<archive path="update\update.rpf" type="RPF7" createIfNotExist="False"><add source="config">common\data\gameconfig.xml</add></archive>""",
                    new() { ["config"] = bytes }
                )
            );
            using var plan = installer.Prepare(pkg);
            Assert.Empty(plan.Errors);
            result = installer.Install(plan, Lib);
        }
        Assert.True(result.State == TxState.Completed, result.Message);
        Assert.Equal(bytes, workspace.Read(workspace.WorkingUpdate, configPath));
        Assert.Equal(dlcList, workspace.Read(workspace.WorkingUpdate, dlcPath));
        if (onigiri)
            Assert.Equal(replacement, Onigiri("gameconfig.xml"));

        Assert.Equal(TxState.Undone, installer.Undo(result.Id, Lib).State);
        Assert.Equal(before, workspace.Read(workspace.WorkingUpdate, configPath));
        if (onigiri)
            Assert.Equal(overlayBefore, Onigiri("gameconfig.xml"));
    }

    [Fact]
    public void EqualForeignMirror_IsNotDeletedByUninstall()
    {
        File.WriteAllText(Path.Combine(Game, "onigiri.asi"), "MZ");
        var dir = Path.Combine(Game, "onigiri/dlcpacks/nos_overdrive");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "dlc.rpf"), DlcRpf());
        var addon = InstallAddon();
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(addon, Lib).State);
        Assert.True(File.Exists(Path.Combine(dir, "dlc.rpf")));
    }

    [Fact]
    public void ConflictingHeapAlias_RejectsWholeProfile()
    {
        File.WriteAllText(Path.Combine(Game, "HeapAdjuster.asi"), "MZ first");
        File.WriteAllText(Path.Combine(Game, "ZHeapAdjuster.asi"), "MZ other");
        using var pkg = OivPackage.Open(
            MakeOiv("""<add source="nve">NVE.asi</add>""", new() { ["nve"] = "MZ nve"u8.ToArray() })
        );
        using var plan = new OivInstaller(OpenGame()).Prepare(pkg);
        Assert.NotEmpty(plan.Errors);
        Assert.Empty(plan.Changes);
        Assert.False(File.Exists(Path.Combine(Game, "NVE.asi")));
    }

    [Theory]
    [InlineData("after-backup:0")]
    [InlineData("after-apply:1")]
    [InlineData("verified")]
    public void InterruptedCompatibilityInstall_RecoversFilesAndReceiptsTogether(string point)
    {
        using var pkg = OivPackage.Open(MakeOiv(NosLike, new() { ["dlc.rpf"] = DlcRpf() }));
        using var plan = new OivInstaller(OpenGame()).Prepare(pkg);
        Assert.Empty(plan.Errors);
        var before = Directory
            .EnumerateFiles(Game, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(Game, f), FileTransactionEngine.Hash);
        string work = Path.Combine(_root, "crash-transactions");
        var engine = new FileTransactionEngine(Game, work)
        {
            FaultPoint = p =>
            {
                if (p == point)
                    throw new SimulatedCrashException(p);
            },
        };
        Assert.Throws<SimulatedCrashException>(() => engine.Execute(plan.Changes));
        Assert.Equal(TxState.RolledBack, Assert.Single(new FileTransactionEngine(Game, work).Recover()).State);
        var after = Directory
            .EnumerateFiles(Game, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(Game, f), FileTransactionEngine.Hash);
        Assert.Equal(before.OrderBy(p => p.Key), after.OrderBy(p => p.Key));
    }

    [Fact]
    public void PoolRequirements_DoNotCrossXPathSelectedSections()
    {
        string Configs(int debug, int release) =>
            "<fwAllConfigs><ConfigArray>"
            + GameConfig(debug)
                .Split("<ConfigArray>")[1]
                .Split("</ConfigArray>")[0]
                .Replace("<Item><Config", "<Item><Build>debug</Build><Config")
            + GameConfig(release)
                .Split("<ConfigArray>")[1]
                .Split("</ConfigArray>")[0]
                .Replace("<Item><Config", "<Item><Build>release</Build><Config")
            + "</ConfigArray></fwAllConfigs>";
        Directory.Delete(Path.Combine(Game, "onigiri"), true);
        WriteUpdate(UpdateDlcList, Configs(1500, 400));
        InstallPackage(
            NosLike
                .Replace("//PoolSizes/Entries[", "//ConfigArray/Item[Build='release']/Config/PoolSizes/Entries[")
                .Replace(
                    "//PoolSizes/Entries/Item[",
                    "//ConfigArray/Item[Build='release']/Config/PoolSizes/Entries/Item["
                ),
            new() { ["dlc.rpf"] = DlcRpf() }
        );
        InstallPackage(
            """<add source="config">onigiri\common\data\gameconfig.xml</add>""",
            new() { ["config"] = Encoding.UTF8.GetBytes(Configs(100, 500)) },
            true
        );
        var doc = XDocument.Parse(Onigiri("gameconfig.xml"));
        Assert.Equal(
            "100",
            doc.Descendants("Item")
                .First(e => e.Element("Build")?.Value == "debug")
                .Descendants("PoolSize")
                .First()
                .Attribute("value")!
                .Value
        );
        Assert.Equal(
            "800",
            doc.Descendants("Item")
                .First(e => e.Element("Build")?.Value == "release")
                .Descendants("PoolSize")
                .First()
                .Attribute("value")!
                .Value
        );
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Bases\":null}")]
    public void CorruptReceipt_RejectsWithoutTouchingFiles(string broken)
    {
        var addon = InstallAddon();
        var receipt = Directory.GetFiles(Path.Combine(Game, "ModHubState/compatibility"), "*.json").Single();
        File.WriteAllText(receipt, broken);
        var result = new OivInstaller(OpenGame()).Undo(addon, Lib);
        Assert.Equal(TxState.Rejected, result.State);
        Assert.True(File.Exists(Path.Combine(Game, "mods/update/x64/dlcpacks/nos_overdrive/dlc.rpf")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Legacy_ProfileAndAddon_BothOrdersAndBothRemovals(bool addonFirst)
    {
        File.Delete(Path.Combine(Game, "GTA5_Enhanced.exe"));
        File.WriteAllText(Path.Combine(Game, "GTA5.exe"), "stub");
        File.WriteAllText(Path.Combine(Game, "RageOpenV.asi"), "MZ");
        Directory.Delete(Path.Combine(Game, "onigiri"), true);
        WriteUpdate(UpdateDlcList, GameConfig(15000));
        string Profile() =>
            InstallPackage(
                """
                <archive path="update\update.rpf" type="RPF7" createIfNotExist="False">
                <add source="config">common\data\gameconfig.xml</add>
                <xml path="common\data\dlclist.xml"><add append="Last" xpath="/SMandatoryPacksData/Paths"><Item>dlcpacks:/NVE/</Item></add></xml>
                </archive><add source="nve">NVE.asi</add>
                """,
                new() { ["config"] = Encoding.UTF8.GetBytes(GameConfig(500)), ["nve"] = "MZ nve"u8.ToArray() },
                true
            );
        int CurrentPool()
        {
            using var r = GTAModManager.Core.Rpf.Rpf7Archive.OpenRead(Path.Combine(Game, "mods/update/update.rpf"));
            var e = (GTAModManager.Core.Rpf.RpfBinaryFile)r.Find(@"common\data\gameconfig.xml")!;
            return int.Parse(
                XDocument
                    .Parse(Encoding.UTF8.GetString(r.ReadContent(e)))
                    .Descendants("PoolSize")
                    .First()
                    .Attribute("value")!
                    .Value
            );
        }
        string addon,
            profile;
        if (addonFirst)
        {
            addon = InstallAddon();
            profile = Profile();
        }
        else
        {
            profile = Profile();
            addon = InstallAddon();
        }
        Assert.Equal(800, CurrentPool());
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(addonFirst ? addon : profile, Lib).State);
        Assert.Equal(addonFirst ? 500 : 15000, CurrentPool());
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(addonFirst ? profile : addon, Lib).State);
        Assert.Equal(15000, CurrentPool());
    }

    [Fact]
    public void CurrentNosPackage_DeclaresMinimumEvenWithoutGameconfigOperations()
    {
        InstallProfile();
        string dlcOnly = """
            <add source="dlc.rpf">update\x64\dlcpacks\nos_overdrive\dlc.rpf</add>
            <add source="second">update\x64\dlcpacks\nos_lsc_entrance\dlc.rpf</add>
            <add source="script">scripts\N.O.S - Nitro Overdrive System.dll</add>
            <archive path="update\update.rpf" type="RPF7" createIfNotExist="False"><xml path="common\data\dlclist.xml">
            <add append="Last" xpath="/SMandatoryPacksData/Paths"><Item>dlcpacks:/nos_overdrive/</Item><Item>dlcpacks:/nos_lsc_entrance/</Item></add>
            </xml></archive>
            """;
        var addon = InstallPackage(
            dlcOnly,
            new()
            {
                ["dlc.rpf"] = DlcRpf(),
                ["second"] = DlcRpf(),
                ["script"] = "MZ script"u8.ToArray(),
            }
        );
        Assert.Equal(800, Pool());
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(addon, Lib).State);
        Assert.Equal(500, Pool());
    }

    [Fact]
    public void ProfileBaselineChange_IsSavedEvenIfAddonKeepsEffectiveFileUnchanged()
    {
        var addon = InstallAddon();
        InstallPackage(
            """<add source="config">onigiri\common\data\gameconfig.xml</add>""",
            new() { ["config"] = Encoding.UTF8.GetBytes(GameConfig(700)) },
            true
        );
        Assert.Equal(800, Pool());
        Assert.Equal(TxState.Undone, new OivInstaller(OpenGame()).Undo(addon, Lib).State);
        Assert.Equal(700, Pool());
    }
}
