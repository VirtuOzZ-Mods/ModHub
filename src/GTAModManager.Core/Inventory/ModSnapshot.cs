using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GTAModManager.Core.Base;
using GTAModManager.Core.Game;
using GTAModManager.Core.Keybinds;
using GTAModManager.Core.Library;
using GTAModManager.Core.Localization;
using GTAModManager.Core.NaturalVision;
using GTAModManager.Core.Transactions;

namespace GTAModManager.Core.Inventory;

/// <summary>A portable copy of the current mod files and the history needed to remove each install again.</summary>
public static class ModSnapshot
{
    public const string ManifestName = "ModHub-backup.json";
    public const string HistoryTitle = "Mod Hub • Restore full backup";
    private const string FileArea = "Game";
    private const string TrainerArea = "Trainer";
    private const string BlobArea = "Undo";
    private const string CacheArea = "NaturalVision";
    private const string TrainerIni = "trainerv.ini";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly string[] Folders = ["mods", "onigiri", "ModHubState", "GMMAddonPeds", "GMMPedSelector"];
    private static readonly string[] BaseFiles =
    [
        "OpenIV.asi",
        "OpenRPF.asi",
        "RageOpenV.asi",
        "dinput8.dll",
        "ScriptHookV.dll",
        "ScriptHookVDotNet.asi",
        "ScriptHookVDotNet.ini",
        "ScriptHookVDotNet2.dll",
        "ScriptHookVDotNet3.dll",
        "TrainerV.asi",
        TrainerIni,
    ];

    private sealed record Payload(string Area, string Rel, long Size, string Hash);

    private sealed record Operation(string Id, string Title, DateTimeOffset Updated, List<SnapshotEdit> Edits);

    private sealed record SnapshotEdit(string Rel, string? Before, string? After);

    private sealed record Manifest(
        int Version,
        string Id,
        string Edition,
        string? Build,
        List<Payload> Files,
        List<Operation> Operations,
        List<BackupRecord> Undo,
        List<NveState> Suites
    );

    private sealed record Source(string Area, string Rel, string Path);

    private sealed record TrainerUndo(byte[]? Previous, string Hash);

    private sealed record ActiveSnapshot(TrainerUndo? Trainer);

    public sealed record Result(string Folder, int Files, long Bytes);

    public sealed record Overview(string Edition, string? Build, int Files, long Bytes);

    public static Overview Inspect(string folder)
    {
        var m = Load(folder);
        return new(m.Edition, m.Build, m.Files.Count, m.Files.Sum(f => f.Size));
    }

    public static Result Save(
        GameInstall game,
        BackupLibrary? library,
        string destination,
        Action<string, int, int>? progress = null,
        string? roamingDirectory = null
    )
    {
        using var gate = GameOperationGate.Acquire(game);
        using var libraryGate = library is null ? null : GameOperationGate.Acquire(library.Root);
        RequireStableGame(game);
        destination = Path.GetFullPath(destination);
        if (Inside(game.Root, destination) || Inside(game.WorkDir, destination))
            throw new IOException(L.T("core.snapshot.outsideGame"));
        CheckLink(destination);
        string edition = game.Edition.ToString();
        var id = Guid.NewGuid().ToString("N");
        var records = library?.Records(edition).ToDictionary(r => r.Id, Paths) ?? new(Paths);
        var journals = game.CreateEngine()
            .History()
            .Where(j =>
                j.State == TxState.Completed
                && Paths.Equals(j.TargetRoot, game.Root)
                && j.Title is not null
                && j.Title != HistoryTitle
                && records.GetValueOrDefault(j.Id)?.Undone != true
            )
            .ToArray();
        var suites = new NveStore(game).Active().ToList();
        var filePaths = journals
            .SelectMany(j => j.Ops)
            .Where(o => o.PostHash is not null)
            .Select(o => o.Rel)
            .Concat(suites.SelectMany(s => s.FinalFiles.Keys))
            .Concat(BaseFiles)
            .Concat(Folders.SelectMany(folder => WalkGameFolder(game, folder)))
            .Distinct(Paths);
        var sources = new List<Source>();
        foreach (string rel in filePaths)
            if (
                CanRestore(game, rel)
                && ExistingRegularFile(game.Root, rel) is { } full
                && !rel.StartsWith(@"ModHubState\snapshot-active\", StringComparison.OrdinalIgnoreCase)
            )
                sources.Add(new(FileArea, rel, full));
        if (sources.Count == 0)
            throw new IOException(L.T("core.snapshot.empty"));
        if (KeybindSwitches.ReadTrainerProfile(game, roamingDirectory) is { Redirected: false } trainer)
            sources.Add(new(TrainerArea, TrainerIni, trainer.Path));
        foreach (var suite in suites)
            if (!string.IsNullOrWhiteSpace(suite.BackupRoot))
            {
                var root = NveStore.CacheDirectory(suite);
                if (Directory.Exists(root))
                    foreach (string rel in Walk(root))
                        sources.Add(new(CacheArea, suite.Id + "\\" + rel, CheckedPath(root, rel)));
            }
        var undo = journals.Select(j => records.GetValueOrDefault(j.Id)).OfType<BackupRecord>().ToList();
        var blobs = undo.SelectMany(Blobs).Distinct(Paths).ToArray();
        if (library is not null)
            foreach (var blob in blobs)
            {
                RequireHash(blob);
                if (!library.HasBlob(blob))
                    throw new IOException(L.T("core.snapshot.undoMissing", blob));
            }
        var operations = journals
            .Select(j => new Operation(
                j.Id,
                j.Title!,
                j.Updated,
                j.Ops.Where(o => CanRestore(game, o.Rel))
                    .Select(o => new SnapshotEdit(o.Rel, o.PreHash, o.PostHash))
                    .ToList()
            ))
            .ToList();
        var estimate =
            sources.Sum(s => new FileInfo(s.Path).Length) + (library is null ? 0 : blobs.Sum(library.BlobSize));
        RequireSpace(destination, estimate);
        Directory.CreateDirectory(destination);
        string name = $"ModHub {edition} {DateTime.Now:yyyy-MM-dd HH-mm-ss} {id[..6]}";
        string final = Path.Combine(destination, name);
        string partial = final + ".partial";
        Directory.CreateDirectory(partial);
        var files = new List<Payload>();
        try
        {
            foreach (var item in sources)
            {
                progress?.Invoke(item.Rel, files.Count, sources.Count + blobs.Length);
                string target = CreatePayloadParent(partial, item.Area, item.Rel);
                var (size, hash) = CopyHashed(item.Path, target);
                files.Add(new(item.Area, item.Rel, size, hash));
            }
            foreach (string blob in blobs)
            {
                progress?.Invoke(blob, files.Count, sources.Count + blobs.Length);
                string target = CreatePayloadParent(partial, BlobArea, blob);
                library!.CopyBlobTo(blob, target);
                if (!Paths.Equals(FileTransactionEngine.Hash(target), blob))
                    throw new IOException(L.T("core.snapshot.damaged", blob));
                files.Add(new(BlobArea, blob, new FileInfo(target).Length, blob));
            }
            File.WriteAllBytes(
                Path.Combine(partial, ManifestName),
                JsonSerializer.SerializeToUtf8Bytes(
                    new Manifest(1, id, edition, ModdingBase.GameVersion(game), files, operations, undo, suites)
                )
            );
            Directory.Move(partial, final);
            return new(final, files.Count, files.Sum(f => f.Size));
        }
        finally
        {
            if (Directory.Exists(partial))
                Directory.Delete(partial, true);
        }
    }

    public static TxResult Restore(
        GameInstall game,
        BackupLibrary library,
        string folder,
        Action<string, int, int>? progress = null,
        string? roamingDirectory = null,
        bool canWriteTrainerProfile = true
    )
    {
        using var gate = GameOperationGate.Acquire(game);
        using var libraryGate = GameOperationGate.Acquire(library.Root);
        RequireStableGame(game);
        folder = Path.GetFullPath(folder);
        var m = Load(folder);
        if (m.Edition != game.Edition.ToString())
            throw new IOException(L.T("core.snapshot.edition", m.Edition, game.Edition));
        string marker = Marker(m.Id);
        if (ExistingRegularFile(game.Root, marker) is not null)
            throw new IOException(L.T("core.snapshot.alreadyRestored"));
        if (!canWriteTrainerProfile && m.Files.Any(file => file.Area == TrainerArea))
            throw new IOException(L.T("core.snapshot.trainerUser"));
        var operations = m.Operations.ToDictionary(op => op.Id, op => RebasedId(op.Id, m.Id, game.Root), Paths);
        var suites = m.Suites.ToDictionary(s => s.Id, Paths);
        var engine = game.CreateEngine();
        string work = Path.Combine(game.WorkDir, "prep", "snapshot-" + Guid.NewGuid().ToString("N"));
        string? trainerStage = null;
        string? trainerTarget = null;
        TxResult? applied = null;
        RequireSpace(game.WorkDir, m.Files.Sum(f => f.Size));
        try
        {
            Directory.CreateDirectory(work);
            var changes = new List<FileChange>();
            for (int i = 0; i < m.Files.Count; i++)
            {
                var file = m.Files[i];
                progress?.Invoke(file.Rel, i, m.Files.Count);
                string source = CheckedPath(folder, file.Area + "\\" + file.Rel);
                string temp = Path.Combine(work, i.ToString());
                var (size, hash) = CopyHashed(source, temp);
                if (size != file.Size || !Paths.Equals(hash, file.Hash))
                    throw new IOException(L.T("core.snapshot.damaged", file.Rel));
            }
            for (int i = 0; i < m.Files.Count; i++)
            {
                var file = m.Files[i];
                string temp = Path.Combine(work, i.ToString());
                switch (file.Area)
                {
                    case FileArea:
                        if (!CanRestore(game, file.Rel))
                            throw new IOException(L.T("core.snapshot.target", file.Rel));
                        string target = CheckedPath(game.Root, file.Rel);
                        changes.Add(new(file.Rel, FileTransactionEngine.HashOrNull(target), temp, MoveSource: true));
                        break;
                    case BlobArea:
                        if (
                            !library.HasBlob(file.Hash)
                            && !Paths.Equals(library.PutBlobFile(temp, BackupOrigin.Mods), file.Hash)
                        )
                            throw new IOException(L.T("core.snapshot.damaged", file.Rel));
                        File.Delete(temp);
                        break;
                    case CacheArea:
                        var p = file.Rel.Split('\\', 2);
                        if (p.Length != 2 || !suites.ContainsKey(p[0]))
                            throw new IOException(L.T("core.snapshot.target", file.Rel));
                        var cacheRel = $"NaturalVision\\Snapshot-{m.Id}-{p[0]}\\{p[1]}";
                        string cache = CheckedPath(library.Root, cacheRel);
                        CopyAtomic(temp, cache);
                        File.Delete(temp);
                        break;
                    case TrainerArea:
                        trainerTarget = TrainerPath(game, roamingDirectory);
                        trainerStage = temp;
                        break;
                }
            }
            foreach (var record in m.Undo)
            {
                if (
                    !operations.TryGetValue(record.Id, out string? id)
                    || record.Edition != m.Edition
                    || record.Undone
                    || record.Files.Any(f => !CanRestore(game, f.Rel))
                    || record.Archives.Any(a => !CanRestore(game, a.Rel))
                )
                    throw new IOException(L.T("core.snapshot.damaged", ManifestName));
                foreach (var blob in Blobs(record))
                    if (!library.HasBlob(blob))
                        throw new IOException(L.T("core.snapshot.undoMissing", blob));
                library.SaveRecord(
                    new BackupRecord
                    {
                        Id = id,
                        Title = record.Title,
                        Edition = m.Edition,
                        Created = record.Created,
                        Files = record.Files,
                        Archives = record.Archives,
                    }
                );
            }
            foreach (var op in m.Operations)
            {
                string id = operations[op.Id];
                if (op.Edits.Any(edit => !CanRestore(game, edit.Rel)))
                    throw new IOException(L.T("core.snapshot.damaged", ManifestName));
                engine.RegisterRestored(
                    id,
                    op.Title,
                    op.Updated,
                    m.Id,
                    op.Edits.Select(e => (e.Rel, e.Before, e.After))
                );
            }
            var store = new NveStore(game);
            foreach (var suite in m.Suites)
            {
                string oldId = suite.Id;
                suite.Id = RebasedGuid(oldId, m.Id, game.Root);
                suite.GameRoot = game.Root;
                suite.BackupRoot = library.Root;
                suite.CacheFolder = $"Snapshot-{m.Id}-{oldId}";
                suite.SnapshotId = m.Id;
                foreach (var component in suite.Components)
                    if (component.TransactionId is { } tx)
                        component.TransactionId = operations.GetValueOrDefault(tx);
                store.Save(suite);
            }
            string markerSource = Path.Combine(work, "snapshot-id");
            var trainer = trainerTarget is null
                ? null
                : new TrainerUndo(ReadTrainerSettings(trainerTarget), FileTransactionEngine.Hash(trainerStage!));
            File.WriteAllBytes(markerSource, JsonSerializer.SerializeToUtf8Bytes(new ActiveSnapshot(trainer)));
            changes.Add(
                new(
                    marker,
                    FileTransactionEngine.HashOrNull(CheckedPath(game.Root, marker)),
                    markerSource,
                    MoveSource: true
                )
            );
            applied = engine.Execute(changes, HistoryTitle);
            if (applied.State == TxState.Completed && trainerStage is not null)
                CopyAtomic(trainerStage, trainerTarget!);
            return applied;
        }
        catch
        {
            if (applied?.State == TxState.Completed)
                engine.Undo(applied.Id);
            throw;
        }
        finally
        {
            if (Directory.Exists(work))
                Directory.Delete(work, true);
        }
    }

    public static TxResult UndoRestore(
        GameInstall game,
        string id,
        string? roamingDirectory = null,
        bool canWriteTrainerProfile = true
    )
    {
        using var gate = GameOperationGate.Acquire(game);
        RequireStableGame(game);
        var engine = game.CreateEngine();
        var journal = engine.LoadJournal(id);
        if (
            journal is not { State: TxState.Completed, Title: HistoryTitle }
            || !Paths.Equals(journal.TargetRoot, game.Root)
        )
            return new(id, TxState.Rejected, L.T("core.snapshot.damaged", id));
        var marker = journal.Ops.SingleOrDefault(op =>
            op.Rel.StartsWith(@"ModHubState\snapshot-active\", StringComparison.OrdinalIgnoreCase)
        );
        if (marker is null)
            return engine.Undo(id);
        string path = CheckedPath(game.Root, marker.Rel);
        var active = JsonSerializer.Deserialize<ActiveSnapshot>(File.ReadAllBytes(path));
        if (active?.Trainer is not { } trainer)
            return engine.Undo(id);
        if (!canWriteTrainerProfile)
            throw new IOException(L.T("core.snapshot.trainerUser"));
        string target = TrainerPath(game, roamingDirectory);
        var current = ReadTrainerSettings(target);
        if (current is null || !Paths.Equals(Convert.ToHexString(SHA256.HashData(current)), trainer.Hash))
            return new(
                id,
                TxState.Rejected,
                L.T("core.keybinds.lineChangedAfterScanningRefresh", "TrainerV", TrainerIni)
            );
        WriteTrainerSettings(target, trainer.Previous);
        try
        {
            var result = engine.Undo(id);
            if (result.State != TxState.Undone)
                WriteTrainerSettings(target, current);
            return result;
        }
        catch
        {
            WriteTrainerSettings(target, current);
            throw;
        }
    }

    private static string TrainerPath(GameInstall game, string? roamingDirectory)
    {
        string roaming = KeybindSwitches.TrainerRoamingDirectory(roamingDirectory);
        if (string.IsNullOrWhiteSpace(roaming))
            throw new IOException(L.T("core.snapshot.target", TrainerIni));
        return CheckedPath(roaming, $"TrainerV\\{game.Edition}\\{TrainerIni}");
    }

    private static byte[]? ReadTrainerSettings(string path)
    {
        if (!File.Exists(path))
            return null;
        if (new FileInfo(path).Length > KeybindScanner.MaxFileSize)
            throw new IOException(L.T("core.oiv.fileTooLargeEditMemory", TrainerIni));
        return File.ReadAllBytes(path);
    }

    private static void WriteTrainerSettings(string target, byte[]? bytes)
    {
        if (bytes is null)
        {
            File.Delete(target);
            return;
        }
        string stage = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(stage, bytes);
            File.Move(stage, target, overwrite: true);
        }
        finally
        {
            File.Delete(stage);
        }
    }

    internal static string Marker(string id) => $@"ModHubState\snapshot-active\{id}.json";

    internal static bool Active(string root, string? id) =>
        id is null || Guid.TryParseExact(id, "N", out _) && File.Exists(Path.Combine(root, Marker(id)));

    private static Manifest Load(string folder)
    {
        string path = CheckedPath(folder, ManifestName);
        if (new FileInfo(path).Length > 32L << 20)
            throw new IOException(L.T("core.snapshot.damaged", ManifestName));
        var m = JsonSerializer.Deserialize<Manifest>(File.ReadAllBytes(path));
        if (
            m is not { Version: 1, Files.Count: > 0 }
            || !Guid.TryParseExact(m.Id, "N", out _)
            || m.Edition is not ("Legacy" or "Enhanced")
            || m.Operations is null
            || m.Undo is null
            || m.Suites is null
        )
            throw new IOException(L.T("core.snapshot.damaged", ManifestName));
        var seen = new HashSet<string>(Paths);
        foreach (var file in m.Files)
        {
            if (
                file is null
                || file.Size < 0
                || file.Area is not (FileArea or TrainerArea or BlobArea or CacheArea)
                || file.Area == TrainerArea && !Paths.Equals(file.Rel, TrainerIni)
                || file.Area == BlobArea && !Paths.Equals(file.Rel, file.Hash)
                || !seen.Add(file.Area + "\\" + Normalize(file.Rel))
            )
                throw new IOException(L.T("core.snapshot.damaged", ManifestName));
            RequireHash(file.Hash);
        }
        if (
            m.Operations.Any(o => o is null || !ValidOperationId(o.Id) || o.Edits is null)
            || m.Suites.Any(s => s is null || s.Edition != m.Edition || !Guid.TryParseExact(s.Id, "N", out _))
        )
            throw new IOException(L.T("core.snapshot.damaged", ManifestName));
        return m;
    }

    private static bool CanRestore(GameInstall game, string rel)
    {
        if (!Paths.Equals(rel, Normalize(rel)))
            return false;
        if (game.Edition == GameEdition.Enhanced && Paths.Equals(rel, ModdingBase.EnhancedLoaderName))
            return true;
        return Paths.Equals(game.MapWriteTarget(rel), rel) && game.WhyProtected(rel) is null;
    }

    private static string Normalize(string rel)
    {
        if (Path.IsPathRooted(rel) || rel.StartsWith('\\') || rel.StartsWith('/'))
            throw new IOException(L.T("core.snapshot.target", rel));
        var clean = GameInstall.Normalize(rel);
        if (
            clean
                .Split('\\')
                .Any(part =>
                    part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                )
        )
            throw new IOException(L.T("core.snapshot.target", rel));
        return clean;
    }

    private static bool Inside(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Paths.Equals(root, path)
            || path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static string CheckedPath(string root, string rel)
    {
        string current = Path.GetFullPath(root);
        CheckLink(current);
        foreach (string part in Normalize(rel).Split('\\'))
        {
            current = Path.Combine(current, part);
            CheckLink(current);
        }
        if (!Inside(root, current))
            throw new IOException(L.T("core.snapshot.target", rel));
        return current;
    }

    private static void CheckLink(string path)
    {
        if (
            (File.Exists(path) || Directory.Exists(path))
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0
        )
            throw new IOException(L.T("core.snapshot.target", path));
    }

    private static string? ExistingRegularFile(string root, string rel)
    {
        string path = CheckedPath(root, rel);
        return File.Exists(path) ? path : null;
    }

    private static IEnumerable<string> WalkGameFolder(GameInstall game, string folder)
    {
        string root = CheckedPath(game.Root, folder);
        return Directory.Exists(root) ? Walk(root).Select(rel => folder + "\\" + rel) : [];
    }

    private static IEnumerable<string> Walk(string root)
    {
        CheckLink(root);
        var dirs = new Stack<string>();
        dirs.Push(root);
        while (dirs.TryPop(out string? dir))
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(dir))
            {
                CheckLink(path);
                if (Directory.Exists(path))
                    dirs.Push(path);
                else
                    yield return Path.GetRelativePath(root, path);
            }
        }
    }

    private static string CreatePayloadParent(string root, string area, string rel)
    {
        string path = CheckedPath(root, area + "\\" + rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static (long Size, string Hash) CopyHashed(string source, string target)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1024 * 1024);
        long size = 0;
        try
        {
            int read;
            while ((read = input.Read(buffer)) > 0)
            {
                output.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
                size += read;
            }
            output.Flush(flushToDisk: true);
            return (size, Convert.ToHexString(hash.GetHashAndReset()));
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CopyAtomic(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(source, temporary);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool ValidOperationId(string id) =>
        id is { Length: 26 } && id[17] == '-' && id[..17].All(char.IsAsciiDigit) && id[18..].All(Uri.IsHexDigit);

    private static string RebasedGuid(string id, string snapshot, string root) =>
        Convert
            .ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{snapshot}/{id}/{root.ToUpperInvariant()}")))[..32]
            .ToLowerInvariant();

    private static string RebasedId(string id, string snapshot, string root) =>
        id[..18] + RebasedGuid(id, snapshot, root)[..8];

    private static IEnumerable<string> Blobs(BackupRecord r) =>
        r
            .Files.Select(f => f.OldBlob)
            .Concat(r.Archives.SelectMany(a => a.Entries.Select(e => e.Old?.Blob)))
            .OfType<string>();

    private static void RequireHash(string hash)
    {
        if (hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new IOException(L.T("core.snapshot.damaged", ManifestName));
    }

    private static void RequireSpace(string destination, long bytes)
    {
        if (bytes > new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace)
            throw new IOException(L.T("core.snapshot.space", BackupLibrary.FormatSize(bytes)));
    }

    private static void RequireStableGame(GameInstall game)
    {
        if (game.IsRunning())
            throw new IOException(L.T("core.common.gameRunningChangesProhibited"));
        if (new ModModeService(game).Inspect().WritesBlocked)
            throw new IOException(L.T("core.oiv.enableModsFinishRestoringFirst"));
    }
}
