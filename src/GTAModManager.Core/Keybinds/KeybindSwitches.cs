using System.Text;
using GTAModManager.Core.Game;
using GTAModManager.Core.Library;
using GTAModManager.Core.Localization;
using GTAModManager.Core.Oiv;
using GTAModManager.Core.Transactions;

namespace GTAModManager.Core.Keybinds;

/// <summary>A mod's own master switch for its hotkeys, found in its settings file.</summary>
/// <param name="HotkeysOn">The mod's hotkeys work now.</param>
public sealed record KeybindSwitch(
    string ModId,
    string ModName,
    string File,
    string Section,
    string Key,
    int Line,
    string Raw,
    bool HotkeysOn,
    string Note
)
{
    public bool InTrainerProfile { get; init; }
}

/// <summary>
/// Known per-mod switches that turn all of a mod's hotkeys on or off at once. Only switches documented by the mod's
/// author are listed: guessing another mod's setting could break it.
/// </summary>
public static class KeybindSwitches
{
    internal const string TrainerIni = "trainerv.ini";
    internal const string TrainerName = "Simple Trainer for GTA V";

    internal sealed record TrainerProfile(string Path, byte[] Bytes, string Text, Encoding Encoding, bool Redirected);

    private sealed record Known(
        string FileName,
        string Section,
        string Key,
        string OnValue,
        string OffValue,
        string NoteKey
    );

    private static readonly Known[] Catalog =
    [
        // Simple Trainer for GTA V (sjaak327): "KeyBindingsDisabled=0 //Key Bindings (except menu keys) disabled on startup".
        new(TrainerIni, "Defaults", "KeyBindingsDisabled", "0", "1", "core.keybinds.switchTrainerV"),
    ];

    public static bool Applies(string rel) =>
        Catalog.Any(k => Path.GetFileName(rel).Equals(k.FileName, StringComparison.OrdinalIgnoreCase));

    // TrainerV stores its own profile outside the portable ModHub folder.
    internal static string TrainerRoamingDirectory(string? overrideDirectory) =>
        overrideDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

    internal static TrainerProfile? ReadTrainerProfile(GameInstall game, string? roamingDirectory)
    {
        if (!File.Exists(Path.Combine(game.Root, "TrainerV.asi")))
            return null;
        var roaming = TrainerRoamingDirectory(roamingDirectory);
        if (string.IsNullOrEmpty(roaming))
            return null;
        var trainer = Path.Combine(roaming, "TrainerV");
        var edition = Path.Combine(trainer, game.Edition.ToString());
        var path = Path.Combine(edition, TrainerIni);
        if (!File.Exists(path))
            return null;
        if (new[] { trainer, edition, path }.Any(p => File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException(L.T("core.installation.fileSystemLinksNotSupported"));
        if (new FileInfo(path).Length > KeybindScanner.MaxFileSize)
            throw new IOException(L.T("core.oiv.fileTooLargeEditMemory", TrainerIni));

        var bytes = File.ReadAllBytes(path);
        var (text, encoding) = KeybindScanner.DecodeText(bytes);
        var location = IniDocument
            .Parse(text)
            .Values.FirstOrDefault(v =>
                v.Section.Equals("Defaults", StringComparison.OrdinalIgnoreCase)
                && v.Key.Equals("IniLocation", StringComparison.OrdinalIgnoreCase)
            )
            ?.Value.Trim('"');
        if (
            string.Equals(
                location?.Replace('/', '\\'),
                Path.Combine(game.Root, TrainerIni),
                StringComparison.OrdinalIgnoreCase
            )
        )
            return null;
        return new(path, bytes, text, encoding, !string.IsNullOrWhiteSpace(location));
    }

    /// <summary>Edits the selected edition's TrainerV profile as the current user.</summary>
    public static TxResult ApplyTrainerProfile(GameInstall game, bool on, string? roamingDirectory = null)
    {
        using var operation = GameOperationGate.Acquire(game);
        if (game.IsRunning())
            return new("", TxState.Rejected, L.T("core.keybinds.gameRunningChangesProhibitedClose"));
        if (ReadTrainerProfile(game, roamingDirectory) is not { Redirected: false } profile)
            return new("", TxState.Rejected, L.T("core.keybinds.bindingNotFoundFileMay"));
        var switches = Find(TrainerIni, profile.Text, useDefault: true).ToList();
        if (switches.Count == 0)
            return new("", TxState.Rejected, L.T("core.keybinds.bindingNotFoundFileMay"));
        var sw = switches[0];
        if (sw.On == on)
            return new(
                "",
                TxState.Rejected,
                L.T(on ? "core.keybinds.switchAlreadyOn" : "core.keybinds.switchAlreadyOff")
            );

        var doc = IniDocument.Parse(profile.Text);
        var value = on ? "0" : "1";
        var text = (
            sw.Line < 0 ? doc.WithAddedSetting(sw.Section, sw.Key, value) : doc.WithValue(sw.Line, value)
        ).ToString();
        var bytes = KeybindEditor.EncodeText(text, profile.Encoding, profile.Bytes);
        if (KeybindScanner.DecodeText(bytes).text != text)
            return new("", TxState.Rejected, L.T("core.keybinds.newValueCannotSavedFile"));
        var temporary = Path.Combine(
            Path.GetDirectoryName(profile.Path)!,
            ".modhub-" + Guid.NewGuid().ToString("N") + ".tmp"
        );
        try
        {
            File.WriteAllBytes(temporary, bytes);
            if (!File.ReadAllBytes(profile.Path).AsSpan().SequenceEqual(profile.Bytes))
                return new(
                    "",
                    TxState.Rejected,
                    L.T("core.keybinds.lineChangedAfterScanningRefresh", sw.Key, TrainerIni)
                );
            File.Replace(temporary, profile.Path, null);
        }
        finally
        {
            File.Delete(temporary);
        }
        return new(
            "",
            TxState.Completed,
            L.T(on ? "core.keybinds.switchOnTitle" : "core.keybinds.switchOffTitle", TrainerName)
        );
    }

    /// <summary>Switches in one settings file (relative path), or none.</summary>
    public static IEnumerable<(string Section, string Key, int Line, string Raw, bool On, string NoteKey)> Find(
        string rel,
        string text
    ) => Find(rel, text, useDefault: false);

    internal static IEnumerable<(string Section, string Key, int Line, string Raw, bool On, string NoteKey)> Find(
        string rel,
        string text,
        bool useDefault
    )
    {
        var known = Catalog.Where(k => Path.GetFileName(rel).Equals(k.FileName, StringComparison.OrdinalIgnoreCase));
        if (!known.Any())
            yield break;
        var doc = IniDocument.Parse(text);
        foreach (var k in known)
        {
            var v = doc.Values.FirstOrDefault(x =>
                x.Section.Equals(k.Section, StringComparison.OrdinalIgnoreCase)
                && x.Key.Equals(k.Key, StringComparison.OrdinalIgnoreCase)
            );
            if (v is null)
            {
                if (useDefault)
                    yield return (k.Section, k.Key, -1, "", true, k.NoteKey);
                continue;
            }
            var raw = v.Value.Trim();
            if (raw == k.OnValue || raw == k.OffValue)
                yield return (v.Section, v.Key, v.Line, v.Value, raw == k.OnValue, k.NoteKey);
        }
    }

    /// <summary>Writes the switch (runs elevated through gmm) as an undoable transaction.</summary>
    public static TxResult Apply(GameInstall game, BackupLibrary? library, string file, bool on)
    {
        if (file.Equals(TrainerIni, StringComparison.OrdinalIgnoreCase) && ReadTrainerProfile(game, null) is not null)
            return ApplyTrainerProfile(game, on);
        if (library is null)
            return new("", TxState.Rejected, L.T("core.keybinds.enableBackupsSettingsChangeHotkeys"));
        if (game.IsRunning())
            return new("", TxState.Rejected, L.T("core.keybinds.gameRunningChangesProhibitedClose"));
        var scan = new KeybindScanner(game, library).Scan();
        var sw = scan.Switches.FirstOrDefault(s => s.File.Equals(file, StringComparison.OrdinalIgnoreCase));
        if (sw is null)
            return new("", TxState.Rejected, L.T("core.keybinds.bindingNotFoundFileMay"));
        if (sw.InTrainerProfile)
            return ApplyTrainerProfile(game, on);
        if (sw.HotkeysOn == on)
            return new(
                "",
                TxState.Rejected,
                L.T(on ? "core.keybinds.switchAlreadyOn" : "core.keybinds.switchAlreadyOff")
            );
        var known = Catalog.First(k =>
            Path.GetFileName(file).Equals(k.FileName, StringComparison.OrdinalIgnoreCase)
            && k.Key.Equals(sw.Key, StringComparison.OrdinalIgnoreCase)
        );
        var title = L.T(on ? "core.keybinds.switchOnTitle" : "core.keybinds.switchOffTitle", sw.ModName);
        return KeybindEditor.WriteValues(
            game,
            library,
            file,
            [(sw.Line, sw.Key, sw.Raw, on ? known.OnValue : known.OffValue)],
            title,
            after => Find(file, after).Any(x => x.Line == sw.Line && x.On == on)
        );
    }
}
