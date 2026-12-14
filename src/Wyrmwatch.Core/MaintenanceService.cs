namespace Wyrmwatch.Core;

public sealed class MaintenanceService(IServerRuntime runtime, ISteamClient steam, BackupEngine backups, JsonStore store, TimeProvider? clock = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly object stateLock = new();
    private readonly Dictionary<string, (DateTimeOffset Since, DateTimeOffset Last, string ProcessKey)> emptySince = [];
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private readonly Dictionary<string, ScheduleState> schedules = store.Read("schedules.json", () => new Dictionary<string, ScheduleState>());
    private bool schedulesDirty;
    public OperationHistory History { get; } = new(store);
    public bool Busy { get; private set; }
    public event Action<string>? Log;
    public event Action? Changed;
    public ScheduleState Schedule(string id) { lock (stateLock) return schedules.GetValueOrDefault(id, new()); }
    public static bool InWindow(ServerProfile p, DateTimeOffset now)
    {
        if (!p.UseMaintenanceWindow) return true;
        var time = TimeOnly.FromDateTime(now.LocalDateTime);
        return p.WindowStart < p.WindowEnd ? time >= p.WindowStart && time < p.WindowEnd : time >= p.WindowStart || time < p.WindowEnd;
    }
    public async Task<ServerSnapshot> ObserveAsync(ServerProfile profile, CancellationToken token = default)
    {
        ServerSnapshot state;
        try { state = await runtime.InspectAsync(profile, token); }
        catch
        {
            // A failed sample breaks the continuous empty interval, even on a quick retry.
            lock (stateLock) emptySince.Remove(profile.Id);
            throw;
        }
        lock (stateLock)
        {
            if (state.Accessible && state.Running && state.Players == 0)
            {
                var now = Now;
                var key = string.Join(';', state.Processes.OrderBy(p => p.Id).Select(p => $"{p.Id}:{p.StartToken ?? p.StartUtc.Ticks.ToString()}"));
                if (emptySince.TryGetValue(profile.Id, out var prior) && prior.ProcessKey == key && now >= prior.Last && now - prior.Last < TimeSpan.FromSeconds(15))
                    emptySince[profile.Id] = (prior.Since, now, key);
                else emptySince[profile.Id] = (now, now, key);
            }
            else emptySince.Remove(profile.Id);
        }
        return state;
    }
    public string? Deferral(ServerProfile profile, ServerSnapshot state, DateTimeOffset now)
    {
        if (!state.Accessible) return "Cannot verify server processes; maintenance deferred.";
        if (!InWindow(profile, now)) return "Waiting for the maintenance window.";
        if (!state.Running) return null;
        if (state.Players is null) return "Player activity is unknown; waiting for reliable activity information.";
        if (state.Players > 0) return $"Waiting for {state.Players} player(s) to leave.";
        lock (stateLock)
            if (!emptySince.TryGetValue(profile.Id, out var observation) || now - observation.Since < TimeSpan.FromSeconds(60) || now - observation.Last >= TimeSpan.FromSeconds(15)) return "Waiting for the server to remain empty for 60 seconds.";
        return null;
    }
    private void WriteLog(string message) { Log?.Invoke(message); }
    private async Task<string> ExecuteAsync(ServerProfile profile, string action, Func<Task<string>> body)
    {
        if (!await gate.WaitAsync(0)) throw new InvalidOperationException("Another server operation is still running.");
        var record = new OperationRecord(Guid.NewGuid().ToString("N"), profile.Id, profile.Name, action, DateTimeOffset.Now, null, "Running", "Starting…");
        try
        {
            using var lease = ServerOperationLease.Acquire(profile);
            if (action is not "Recover interrupted restore" and not "Stop server" and not "Check for updates") backups.EnsureNoPendingRestore(profile);
            profile.Validate(); Busy = true; History.Save(record); Changed?.Invoke(); WriteLog($"{profile.Name}: {action}");
            var result = await body();
            History.Save(record with { Finished = DateTimeOffset.Now, Status = result.StartsWith("Waiting", StringComparison.Ordinal) ? "Deferred" : "Succeeded", Detail = result });
            WriteLog(result); return result;
        }
        catch (Exception e)
        {
            History.Save(record with { Finished = DateTimeOffset.Now, Status = "Failed", Detail = e.Message }); WriteLog(e.Message); throw;
        }
        finally { Busy = false; gate.Release(); Changed?.Invoke(); }
    }
    public Task<string> BackupAsync(ServerProfile p) => BackupAsync(p, automatic: false);
    private Task<string> BackupAsync(ServerProfile p, bool automatic) => ExecuteAsync(p, "Create backup", async () =>
    {
        var state = await ObserveAsync(p);
        if (automatic && (!state.Accessible || state.Running && state.Players is null))
            return "Waiting: server or player activity is unknown. Scheduled backup deferred.";
        var result = await backups.CreateAsync(p, automatic ? "Scheduled backup" : "Manual backup", state.Running); backups.Prune(p);
        return $"Verified backup saved: {Path.GetFileName(result.Path)}";
    });
    public Task<string> CheckAsync(ServerProfile p) => ExecuteAsync(p, "Check for updates", async () => (await steam.CheckAsync(p, WriteLog)).Summary);
    public Task<string> StartAsync(ServerProfile p) => ExecuteAsync(p, "Start server", async () =>
    {
        await StartRuntimeAsync(p); return "Server process started. Watch the server log for world readiness.";
    });
    public Task<string> StopAsync(ServerProfile p, bool restart = false) => ExecuteAsync(p, restart ? "Restart server" : "Stop server", async () =>
    {
        var before = await runtime.InspectAsync(p);
        if (!before.Accessible) throw new IOException("Cannot verify server state.");
        if (!before.Running) return "The server is already stopped.";
        if (!restart && backups.HasPendingRestore(p))
        {
            await runtime.StopAsync(p);
            return "Server stopped. Recover the interrupted restore before starting or changing files.";
        }
        await backups.CreateAsync(p, restart ? "Before restart" : "Before stop", true);
        await runtime.StopAsync(p);
        await backups.CreateAsync(p, "After shutdown", false);
        if (restart) await StartRuntimeAsync(p);
        backups.Prune(p); return restart ? "Server restarted." : "Server stopped and backed up.";
    });
    public Task<string> UpdateAsync(ServerProfile p, bool automatic = false) => ExecuteAsync(p, automatic ? "Automatic update" : "Update server", async () =>
    {
        var build = await steam.CheckAsync(p, WriteLog);
        if (build.Installed is null || build.Available is null) throw new IOException("Build information is incomplete. No server files were changed.");
        if (!build.UpdateAvailable) return build.Summary;
        var state = await ObserveAsync(p);
        var deferred = Deferral(p, state, Now);
        // Both manual and automatic updates respect the empty-server policy.
        if (deferred is not null) return "Waiting: " + deferred;
        await backups.CreateAsync(p, "Before update", state.Running);
        if (state.Running)
        {
            var latest = await ObserveAsync(p);
            deferred = Deferral(p, latest, Now);
            if (deferred is not null) return "Waiting: " + deferred;
            if (!latest.Running) return "Waiting: the server stopped during backup. Check its state before updating.";
            await runtime.StopAsync(p);
            try { await backups.CreateAsync(p, "Stopped before update", false); }
            catch { await StartRuntimeAsync(p); throw; }
        }
        var stopped = await runtime.InspectAsync(p);
        if (!stopped.Accessible || stopped.Running) throw new IOException("The server is not confirmed stopped. Update cancelled.");
        await steam.InstallAsync(p, false, WriteLog);
        if (steam.InstalledBuild(p) != build.Available) throw new IOException("Installed build does not match the checked version. The server remains stopped for investigation.");
        if (state.Running) await StartRuntimeAsync(p);
        backups.Prune(p); return $"Updated to build {build.Available}.";
    });
    public Task<string> InstallAsync(ServerProfile p) => ExecuteAsync(p, "Install server", async () =>
    {
        var state = await runtime.InspectAsync(p);
        if (!state.Accessible || state.Running) throw new IOException("Stop the server before installation.");
        if (File.Exists(p.Launcher)) throw new IOException("An installation already exists here. Connect it and use Update server instead.");
        if (Directory.Exists(p.InstallPath) && Directory.EnumerateFileSystemEntries(p.InstallPath).Any()) throw new IOException("New installations require an empty folder. Existing files were preserved.");
        await steam.InstallAsync(p, false, WriteLog); return "Server installed. Configure its owner, world and passwords before starting.";
    });
    public Task<string> SaveConfigurationAsync(ServerProfile p, IReadOnlyDictionary<string, string> values) => ExecuteAsync(p, "Write game configuration", async () =>
    {
        var state = await runtime.InspectAsync(p);
        if (!state.Accessible || state.Running) throw new IOException("Stop the server before changing its game configuration.");
        SafePaths.NoLinks(p.ConfigPath);
        var original = File.Exists(p.ConfigPath) ? await File.ReadAllTextAsync(p.ConfigPath) : "";
        var merged = GameConfiguration.Merge(original, values);
        if (File.Exists(p.ConfigPath)) await backups.CreateAsync(p, "Before configuration change", false);
        state = await runtime.InspectAsync(p);
        if (!state.Accessible || state.Running) throw new IOException("The server started while preparing the change. Configuration was not changed.");
        if ((File.Exists(p.ConfigPath) ? await File.ReadAllTextAsync(p.ConfigPath) : "") != original) throw new IOException("Configuration changed while preparing the edit. Reload it before saving.");
        AtomicFile.Write(p.ConfigPath, merged, privateFile: true);
        new AdminPasswordStore(store).Remember(p, values.GetValueOrDefault("AdminPassword", ""));
        return "Game configuration saved. Previous settings are preserved in the backup.";
    });
    private async Task StartRuntimeAsync(ServerProfile profile)
    {
        var state = await runtime.InspectAsync(profile);
        if (!state.Accessible) throw new IOException("Cannot verify server state. No settings were changed.");
        if (state.Running) throw new IOException("The server is already running. No settings were changed.");
        SafePaths.NoLinks(profile.ConfigPath);
        var original = File.Exists(profile.ConfigPath) ? await File.ReadAllTextAsync(profile.ConfigPath) : "";
        var values = GameConfiguration.ReadText(original);
        var passwords = new AdminPasswordStore(store);
        if (!string.IsNullOrWhiteSpace(values.GetValueOrDefault("AdminPassword"))) passwords.Remember(profile, values["AdminPassword"]);
        else if (passwords.Read(profile) is { } password)
        {
            values["AdminPassword"] = password;
            var restored = GameConfiguration.Merge(original, values);
            state = await runtime.InspectAsync(profile);
            if (!state.Accessible || state.Running || !File.Exists(profile.ConfigPath) || await File.ReadAllTextAsync(profile.ConfigPath) != original)
                throw new IOException("Server state or configuration changed while preparing its saved admin password. No settings were overwritten.");
            SafePaths.NoLinks(profile.ConfigPath);
            AtomicFile.Write(profile.ConfigPath, restored, privateFile: true);
        }
        await runtime.StartAsync(profile);
    }
    public Task<string> RestoreAsync(ServerProfile p, string archive) => ExecuteAsync(p, "Restore backup", async () =>
    {
        var recovery = await backups.RestoreAsync(p, archive, async () => { var state = await runtime.InspectAsync(p); return state.Accessible && !state.Running; });
        return $"Backup restored. Previous files retained in {recovery}. The server remains stopped.";
    });
    public Task<string> RecoverRestoreAsync(ServerProfile p) => ExecuteAsync(p, "Recover interrupted restore", () =>
        backups.RecoverInterruptedRestoreAsync(p, async () => { var state = await runtime.InspectAsync(p); return state.Accessible && !state.Running; }));
    public async Task TickAsync(IReadOnlyList<ServerProfile> profiles, CancellationToken token = default)
    {
        if (Busy) return;
        foreach (var p in profiles)
        {
            token.ThrowIfCancellationRequested();
            // The host observes every profile independently. Only due actions need a fresh
            // inspection here so a broken server cannot block a different server's schedule.
            if (!p.AutoBackup && !p.AutoUpdate) continue;
            var state = Schedule(p.Id); var now = Now;
            state = state with { NextBackup = p.AutoBackup ? state.NextBackup ?? now.AddHours(p.BackupHours) : null, NextUpdate = p.AutoUpdate ? state.NextUpdate ?? now.AddMinutes(p.UpdateMinutes) : null };
            if (p.AutoBackup && state.NextBackup <= now)
            {
                try
                {
                    var result = await BackupAsync(p, automatic: true);
                    state = state with { NextBackup = result.StartsWith("Waiting", StringComparison.Ordinal) ? now.AddMinutes(5) : now.AddHours(p.BackupHours) };
                }
                catch (Exception e) { WriteLog("Scheduled backup: " + e.Message); state = state with { NextBackup = now.AddMinutes(15) }; }
            }
            if (p.AutoUpdate && state.NextUpdate <= now)
            {
                try { var result = await UpdateAsync(p, true); state = state with { NextUpdate = now.AddMinutes(result.StartsWith("Waiting") ? 5 : p.UpdateMinutes) }; }
                catch (Exception e) { WriteLog("Scheduled update: " + e.Message); state = state with { NextUpdate = now.AddMinutes(15) }; }
            }
            lock (stateLock)
            {
                if (schedules.GetValueOrDefault(p.Id) != state)
                {
                    schedules[p.Id] = state;
                    schedulesDirty = true;
                }
                PersistSchedules();
            }
        }
    }
    public void ResetSchedule(string id) { lock (stateLock) { schedulesDirty |= schedules.Remove(id); PersistSchedules(); } }
    private void PersistSchedules()
    {
        if (!schedulesDirty) return;
        store.Write("schedules.json", schedules);
        schedulesDirty = false;
    }
}
