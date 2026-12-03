using GTAModManager.Core.Game;
using GTAModManager.Core.Inventory;
using GTAModManager.Core.Library;
using GTAModManager.Core.Transactions;

namespace GTAModManager.Core.Tests;

public sealed class ModSnapshotReleaseTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("modhub-snapshot-release-").FullName;

    [Fact]
    public void ActiveSnapshotCannotOverwriteItsOwnUndoRecord()
    {
        var source = Game("Source");
        var target = Game("Target");
        var library = BackupLibrary.Create(Path.Combine(_root, "Library"), 1L << 28);
        File.WriteAllText(Path.Combine(source.Root, "TrainerV.asi"), "test mod");
        string backup = ModSnapshot.Save(source, null, Path.Combine(_root, "Snapshots"), roamingDirectory: "").Folder;

        var first = ModSnapshot.Restore(target, library, backup);
        Assert.Equal(TxState.Completed, first.State);
        Assert.Throws<IOException>(() => ModSnapshot.Restore(target, library, backup));
        Assert.Equal(TxState.Undone, ModSnapshot.UndoRestore(target, first.Id).State);
        Assert.False(File.Exists(Path.Combine(target.Root, "TrainerV.asi")));
        Assert.Equal(TxState.Completed, ModSnapshot.Restore(target, library, backup).State);
    }

    [Fact]
    public void RestoreAndUndoCannotWriteToADifferentWindowsUsersTrainerProfile()
    {
        var source = Game("Source");
        var target = Game("Target");
        var library = BackupLibrary.Create(Path.Combine(_root, "Library"), 1L << 28);
        string roaming = Path.Combine(_root, "Roaming");
        string settings = Path.Combine(roaming, "TrainerV", "Legacy", "trainerv.ini");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, "[Defaults]\nKeyBindingsDisabled=1");
        File.WriteAllText(Path.Combine(source.Root, "TrainerV.asi"), "test mod");
        string backup = ModSnapshot
            .Save(source, null, Path.Combine(_root, "Snapshots"), roamingDirectory: roaming)
            .Folder;
        File.WriteAllText(settings, "previous profile");

        Assert.Throws<IOException>(() =>
            ModSnapshot.Restore(target, library, backup, roamingDirectory: roaming, canWriteTrainerProfile: false)
        );
        Assert.Equal("previous profile", File.ReadAllText(settings));
        Assert.False(File.Exists(Path.Combine(target.Root, "TrainerV.asi")));

        var restored = ModSnapshot.Restore(target, library, backup, roamingDirectory: roaming);
        Assert.Equal(TxState.Completed, restored.State);
        Assert.Throws<IOException>(() =>
            ModSnapshot.UndoRestore(target, restored.Id, roaming, canWriteTrainerProfile: false)
        );
        Assert.Contains("KeyBindingsDisabled=1", File.ReadAllText(settings));
        Assert.Equal(TxState.Undone, ModSnapshot.UndoRestore(target, restored.Id, roaming).State);
        Assert.Equal("previous profile", File.ReadAllText(settings));
    }

    private GameInstall Game(string name)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, name)).FullName;
        File.WriteAllText(Path.Combine(folder, "GTA5.exe"), "test exe");
        return GameInstall.Open(folder);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
