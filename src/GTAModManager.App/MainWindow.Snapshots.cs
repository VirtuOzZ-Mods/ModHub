using System.IO;
using System.Text.Json;
using System.Windows;
using GTAModManager.Core.Discover;
using GTAModManager.Core.Game;
using GTAModManager.Core.Inventory;
using GTAModManager.Core.Library;
using GTAModManager.Core.Localization;
using Microsoft.Win32;

namespace GTAModManager.App;

public partial class MainWindow
{
    private async Task BackupModSavesAsync(GameInstall? game, string id, string modTitle)
    {
        if (_isBusy)
            return;
        string title = L.T("ui.modSaves.backup");
        if (game is null)
        {
            MessageBox.Show(this, L.T("ui.common.selectGameLeft"), title);
            return;
        }
        string? folder = PickSnapshotFolder(L.T("ui.modSaves.destination"), _settings.BackupDir);
        if (folder is null)
            return;

        SetBusy(true, title, modTitle);
        try
        {
            var result = await Task.Run(() => ModSaveBackup.Create(game, id, folder));
            string message = result is null
                ? L.T("ui.modSaves.empty", modTitle, game.Edition)
                : L.T("ui.modSaves.saved", result.Path, result.Files);
            MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Installation.InstallUi.Error(this, ex);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnSnapshotDefault(object sender, RoutedEventArgs e) => await SaveSnapshotAsync(choose: false);

    private async void OnSnapshotChoose(object sender, RoutedEventArgs e) => await SaveSnapshotAsync(choose: true);

    private async Task SaveSnapshotAsync(bool choose)
    {
        if (SnapshotGame() is not { } game)
            return;
        string? folder = _settings.BackupDir;
        if (choose || folder is null || !Directory.Exists(folder))
            folder = PickSnapshotFolder(L.T("ui.snapshot.destination"), folder);
        if (folder is null)
            return;
        await RunSnapshotCommandAsync(L.T("ui.snapshot.save"), "snapshot-save", game.Root, folder);
    }

    private async void OnSnapshotRestore(object sender, RoutedEventArgs e)
    {
        if (SnapshotGame() is not { } game)
            return;
        string? folder = PickSnapshotFolder(L.T("ui.snapshot.restore"), _settings.BackupDir);
        if (folder is null)
            return;
        try
        {
            var snapshot = await Task.Run(() => ModSnapshot.Inspect(folder));
            if (!snapshot.Edition.Equals(game.Edition.ToString(), StringComparison.Ordinal))
                throw new IOException(L.T("core.snapshot.edition", snapshot.Edition, game.Edition));
            if (
                MessageBox.Show(
                    this,
                    L.T(
                        "ui.snapshot.restoreConfirm",
                        snapshot.Edition,
                        snapshot.Files,
                        BackupLibrary.FormatSize(snapshot.Bytes)
                    ),
                    L.T("ui.snapshot.restore"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No
                ) != MessageBoxResult.Yes
                || !SnapshotLibrary()
            )
                return;
            await RunSnapshotCommandAsync(L.T("ui.snapshot.restore"), "snapshot-restore", game.Root, folder);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            Installation.InstallUi.Error(this, ex);
        }
    }

    private async void OnStockGameConfig(object sender, RoutedEventArgs e) =>
        await RestoreStockDocumentAsync(isConfig: true);

    private async void OnStockDlcList(object sender, RoutedEventArgs e) =>
        await RestoreStockDocumentAsync(isConfig: false);

    private async Task RestoreStockDocumentAsync(bool isConfig)
    {
        if (SnapshotGame() is not { } game)
            return;
        var title = L.T(isConfig ? "ui.snapshot.stockConfig" : "ui.snapshot.stockDlc");
        var body = L.T(isConfig ? "ui.snapshot.configConfirm" : "ui.snapshot.dlcConfirm", game.Edition);
        if (
            MessageBox.Show(this, body, title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No)
                != MessageBoxResult.Yes
            || !SnapshotLibrary()
        )
            return;
        await RunSnapshotCommandAsync(title, "stock-document", game.Root, isConfig ? "gameconfig" : "dlclist");
    }

    private bool SnapshotLibrary()
    {
        if (_settings.OpenLibrary() is not null)
            return true;
        MessageBox.Show(this, L.T("ui.snapshot.needLibrary"), L.T("ui.common.backups"));
        return ShowBackupSetup() && _settings.OpenLibrary() is not null;
    }

    private GameInstall? SnapshotGame()
    {
        if (_isBusy)
            return null;
        if (Current is { } game)
        {
            if (!game.IsRunning())
                return game;
            MessageBox.Show(this, L.T("core.common.gameRunningChangesProhibited"), L.T("ui.common.gameRunning"));
        }
        else
            MessageBox.Show(this, L.T("ui.common.selectGameLeft"), L.T("ui.common.backups"));
        return null;
    }

    private string? PickSnapshotFolder(string title, string? initial)
    {
        var dialog = new OpenFolderDialog { Title = title };
        if (initial is not null && Directory.Exists(initial))
            dialog.InitialDirectory = initial;
        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private async Task RunSnapshotCommandAsync(string title, params string[] args)
    {
        SetBusy(true, title, "");
        try
        {
            var (code, output) = await RunGmmWithOutputAsync(
                line => Dispatcher.BeginInvoke(() => BusyText.Text = line),
                args
            );
            var lines = output
                .Trim()
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            string message = string.Join(
                Environment.NewLine,
                lines.TakeLast(code == 0 && args[0] == "snapshot-save" ? 2 : 1)
            );
            MessageBox.Show(
                this,
                message,
                title,
                MessageBoxButton.OK,
                code == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning
            );
            RefreshHistory();
            RefreshBackupInfo();
            RefreshGameControls();
            _ = MyModsView.ScanAsync(Current, force: true);
        }
        catch (Exception ex)
            when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Installation.InstallUi.Error(this, ex);
        }
        finally
        {
            SetBusy(false);
        }
    }
}
