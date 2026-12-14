using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Wyrmwatch.Core;

public sealed partial class BackupEngine
{
    // Persisted archive-format identifier: retain compatibility with existing recovery points.
    public const string Product = "Dragonwilds.NativeManager";
    private static readonly string[] folders = ["SaveGames", "Config"];
    // Backups and staged restores include game passwords. Restrict access at creation,
    // including partial archives, even when the destination uses a permissive umask.
    private static FileStream CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            BufferSize = 81920, Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }
    public async Task<BackupInfo> CreateAsync(ServerProfile profile, string reason, bool running, CancellationToken token = default)
    {
        profile.Validate();
        EnsureNoPendingRestore(profile);
        SafePaths.NoLinks(profile.SavedPath);
        var files = SourceFiles(profile).ToArray();
        if (files.Length == 0) throw new IOException("No save or configuration files were found. No backup was created.");
        Directory.CreateDirectory(profile.BackupPath);
        var target = Path.Combine(profile.BackupPath, $"dw-{profile.Id}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.zip");
        var partial = target + ".partial";
        var inventory = new List<BackupFile>();
        try
        {
            await using (var stream = CreatePrivateFile(partial))
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                {
                    foreach (var source in files)
                    {
                        token.ThrowIfCancellationRequested(); SafePaths.NoLinks(source);
                        var before = new FileInfo(source);
                        var length = before.Length; var written = before.LastWriteTimeUtc;
                        var relative = Path.GetRelativePath(profile.SavedPath, source).Replace('\\', '/');
                        var entry = zip.CreateEntry(relative, CompressionLevel.Optimal);
                        entry.LastWriteTime = new DateTimeOffset(written < new DateTime(1980, 1, 1) ? new DateTime(1980, 1, 1) : written);
                        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, true))
                        await using (var output = entry.Open())
                        {
                            var buffer = new byte[81920]; int read;
                            while ((read = await input.ReadAsync(buffer, token)) > 0) { hash.AppendData(buffer, 0, read); await output.WriteAsync(buffer.AsMemory(0, read), token); }
                        }
                        before.Refresh();
                        if (before.Length != length || before.LastWriteTimeUtc != written) throw new IOException("A game file changed during backup. Retry after the next save completes.");
                        inventory.Add(new(relative, length, Convert.ToHexString(hash.GetHashAndReset()), written));
                    }
                    var manifest = new BackupManifest(1, Product, SafePaths.Full(profile.InstallPath), profile.Id, SafePaths.Full(profile.SavedPath), DateTimeOffset.UtcNow, reason, running, inventory);
                    await using var manifestStream = zip.CreateEntry("manifest.json").Open();
                    await JsonSerializer.SerializeAsync(manifestStream, manifest, JsonStore.Options, token);
                }
                await stream.FlushAsync(token); stream.Flush(true);
            }
            // Recheck the entire source set after the archive is closed, not just one file at a time.
            var afterFiles = SourceFiles(profile).ToArray();
            if (!files.SequenceEqual(afterFiles, StringComparer.OrdinalIgnoreCase)) throw new IOException("The save file set changed during backup.");
            foreach (var file in inventory)
            {
                var source = SafePaths.Resolve(profile.SavedPath, file.Entry);
                await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (Convert.ToHexString(await SHA256.HashDataAsync(input, token)) != file.Sha256) throw new IOException("Game data changed during backup. The incomplete archive was discarded.");
            }
            var verified = await VerifyAsync(partial, profile, token);
            File.Move(partial, target);
            return new(target, verified, new FileInfo(target).Length);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }
    public void Prune(ServerProfile profile)
    {
        EnsureNoPendingRestore(profile);
        // Only our completed archives belonging to this profile and this exact installation are eligible.
        foreach (var old in List(profile).Skip(profile.RetainBackups))
        {
            SafePaths.NoLinks(old.Path);
            File.Delete(old.Path);
        }
    }
    private static IEnumerable<string> SourceFiles(ServerProfile profile)
    {
        var result = new List<string>();
        foreach (var folder in folders)
        {
            var path = Path.Combine(profile.SavedPath, folder);
            if (!Directory.Exists(path)) continue;
            Walk(path, result);
        }
        return result.Order(StringComparer.OrdinalIgnoreCase);
    }
    private static void Walk(string folder, List<string> result)
    {
        SafePaths.NoLinks(folder);
        foreach (var file in Directory.EnumerateFiles(folder)) { SafePaths.NoLinks(file); result.Add(file); }
        foreach (var child in Directory.EnumerateDirectories(folder)) Walk(child, result);
    }
    public IReadOnlyList<BackupInfo> List(ServerProfile profile)
    {
        if (!Directory.Exists(profile.BackupPath)) return [];
        SafePaths.NoLinks(profile.BackupPath);
        return Directory.EnumerateFiles(profile.BackupPath, $"dw-{profile.Id}-*.zip").Select(ReadInfo)
            .OfType<BackupInfo>().Where(b => b.Manifest.ProfileId == profile.Id && SafePaths.Same(b.Manifest.Installation, profile.InstallPath) && SafePaths.Same(b.Manifest.DataRoot, profile.SavedPath))
            .OrderByDescending(b => b.Manifest.Created).ToArray();
    }
    public static BackupInfo? ReadInfo(string path)
    {
        try
        {
            SafePaths.NoLinks(path);
            using var zip = ZipFile.OpenRead(path);
            return new(path, ReadManifest(zip), new FileInfo(path).Length);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
    // Validate the inventory before it can appear in the UI or count toward retention.
    private static BackupManifest ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry("manifest.json");
        if (entry is null || entry.Length > 8_000_000) throw new IOException("The backup manifest is missing or too large.");
        using var stream = entry.Open();
        var manifest = JsonSerializer.Deserialize<BackupManifest>(stream, JsonStore.Options);
        if (manifest is not { Product: Product, Format: 1, Files.Count: > 0 } || string.IsNullOrWhiteSpace(manifest.ProfileId)
            || !Path.IsPathFullyQualified(manifest.Installation) || !Path.IsPathFullyQualified(manifest.DataRoot))
            throw new IOException("This is not a supported backup archive.");
        // Normalize here so an invalid path can only disqualify this one archive.
        manifest = manifest with { Installation = Path.GetFullPath(manifest.Installation), DataRoot = Path.GetFullPath(manifest.DataRoot) };
        if (zip.Entries.Count != manifest.Files.Count + 1) throw new IOException("Archive inventory is incomplete.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Entry) || file.Entry.IndexOfAny(['\\', ':', '\0']) >= 0 ||
                file.Length < 0 || file.Sha256 is not { Length: 64 } || !file.Sha256.All(char.IsAsciiHexDigit))
                throw new IOException("The backup file inventory is invalid.");
            var parts = file.Entry.Split('/');
            if (parts.Length < 2 || !folders.Contains(parts[0], StringComparer.Ordinal) || parts.Any(part => part is "" or "." or "..") || !seen.Add(file.Entry))
                throw new IOException("Unexpected or duplicate archive path.");
            if (zip.GetEntry(file.Entry)?.Length != file.Length) throw new IOException("A backup file is missing or has the wrong size.");
        }
        return manifest;
    }
    public async Task<BackupManifest> VerifyAsync(string path, ServerProfile profile, CancellationToken token = default)
    {
        SafePaths.NoLinks(path);
        try
        {
            using var zip = ZipFile.OpenRead(path);
            var manifest = ReadManifest(zip);
            if (manifest.ProfileId != profile.Id || !SafePaths.Same(manifest.Installation, profile.InstallPath)) throw new IOException("This backup belongs to a different server.");
            if (!SafePaths.Same(manifest.DataRoot, profile.SavedPath)) throw new IOException("This backup uses a different save-data folder. Check your server connection before restoring.");
            foreach (var file in manifest.Files)
            {
                SafePaths.Resolve(profile.SavedPath, file.Entry);
                await using var input = zip.GetEntry(file.Entry)!.Open();
                if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input, token)), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("Backup integrity check failed.");
            }
            return manifest;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
        { throw new IOException("The backup archive is damaged or invalid.", error); }
    }
    public async Task<string> RestoreAsync(ServerProfile profile, string archive, Func<Task<bool>> isStopped, CancellationToken token = default)
    {
        profile.Validate();
        EnsureNoPendingRestore(profile);
        var manifest = await VerifyAsync(archive, profile, token);
        if (!await isStopped()) throw new IOException("Stop the server before restoring a backup.");
        // A missing/empty tree is a legitimate recovery target, not a failed backup.
        if (SourceFiles(profile).Any()) await CreateAsync(profile, "Before restore", false, token);
        var parent = Path.GetDirectoryName(SafePaths.Full(profile.SavedPath))!;
        var stage = Path.Combine(parent, ".restore-" + Guid.NewGuid().ToString("N"));
        var previous = Path.Combine(parent, ".recovery-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage); Directory.CreateDirectory(previous);
        using (var zip = ZipFile.OpenRead(archive))
        {
            foreach (var file in manifest.Files)
            {
                var path = SafePaths.Resolve(stage, file.Entry);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var entry = zip.GetEntry(file.Entry);
                if (entry is null || entry.Length != file.Length) throw new IOException("The archive changed after verification. Active game files were not changed.");
                await using (var input = entry.Open())
                await using (var output = CreatePrivateFile(path))
                { await input.CopyToAsync(output, token); await output.FlushAsync(token); output.Flush(true); }
                await using var staged = File.OpenRead(path);
                if (!string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(staged, token)), file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("Staged restore integrity failed. Active game files were not changed.");
            }
        }
        if (!await isStopped()) throw new IOException("The server started during restore preparation. Nothing was replaced.");
        token.ThrowIfCancellationRequested();
        // Config-only recovery points preserve worlds. World recovery points replace the
        // complete covered tree, including folders absent from that recovery point.
        var covered = RestoreFolders(manifest);
        var originals = await InventoryAsync(profile, covered, token);
        if (!await isStopped()) throw new IOException("The server started during restore preparation. Nothing was replaced.");
        token.ThrowIfCancellationRequested();
        var transaction = new RestoreTransaction(SafePaths.Full(profile.SavedPath), stage, previous,
            covered.ToDictionary(f => f, f => Directory.Exists(Path.Combine(profile.SavedPath, f))),
            covered.ToDictionary(f => f, f => Directory.Exists(Path.Combine(stage, f))), originals, manifest.Files);
        WriteTransaction(profile, transaction);
        RestoreCheckpoint?.Invoke("Journal");
        try
        {
            foreach (var folder in covered)
            {
                if (!await isStopped()) throw new IOException("The server started during restore. Stop it before recovering the interrupted restore.");
                var incoming = Path.Combine(stage, folder);
                var destination = Path.Combine(profile.SavedPath, folder);
                SafePaths.NoLinks(destination); Directory.CreateDirectory(profile.SavedPath);
                if (Directory.Exists(destination)) { Directory.Move(destination, Path.Combine(previous, folder)); RestoreCheckpoint?.Invoke("Retained:" + folder); }
                if (Directory.Exists(incoming)) { Directory.Move(incoming, destination); RestoreCheckpoint?.Invoke("Installed:" + folder); }
            }
            await VerifyActiveAsync(profile, transaction with { Committed = true }, CancellationToken.None);
            WriteTransaction(profile, transaction with { Committed = true });
            RestoreCheckpoint?.Invoke("Committed");
            DeleteTransaction(profile);
        }
        catch (Exception error) when (error is not RestoreInterruptedException)
        {
            // Ordinary failures attempt rollback. If rollback itself fails, the durable
            // journal remains and subsequent starts/writes must remain blocked.
            await RecoverInterruptedRestoreAsync(profile, isStopped, CancellationToken.None);
            throw;
        }
        return previous;
    }
}
