using Wyrmwatch.Core;

namespace Wyrmwatch.Core.Tests;

public class MaintenanceTests
{
    [Fact]
    public async Task PasswordSurvivesGameRewriteAndManagerReopenWithoutChangingWorld()
    {
        using var f = new Fixture(); var runtime = new Runtime();
        var service = new MaintenanceService(runtime, new Steam(), new(), new(f.Root));
        await service.StartAsync(f.Profile);
        runtime.State = ServerSnapshot.Offline;
        File.WriteAllText(f.Profile.ConfigPath, File.ReadAllText(f.Profile.ConfigPath).Replace("AdminPassword=test-only\n", ""));
        var rewritten = File.ReadAllText(f.Profile.ConfigPath);
        var reopened = new MaintenanceService(runtime, new Steam(), new(), new(f.Root));
        await reopened.StartAsync(f.Profile);
        Assert.Equal("test-only", GameConfiguration.Read(f.Profile.ConfigPath)["AdminPassword"]);
        Assert.Equal(rewritten.TrimEnd(), File.ReadAllText(f.Profile.ConfigPath).Replace("AdminPassword=test-only\n", "").TrimEnd());
        Assert.Equal("precious world data", File.ReadAllText(Path.Combine(f.Profile.SavedPath, "SaveGames", "world.sav")));
        Assert.Equal(2, runtime.Starts);
    }
    [Fact]
    public async Task LinkedConfigurationCannotSupplyACachedPasswordOrStartTheServer()
    {
        if (OperatingSystem.IsWindows()) return;
        using var f = new Fixture(); var runtime = new Runtime(); var store = new JsonStore(f.Root);
        var external = Path.Combine(f.Root, "external.ini");
        File.Move(f.Profile.ConfigPath, external);
        File.CreateSymbolicLink(f.Profile.ConfigPath, external);
        var service = new MaintenanceService(runtime, new Steam(), new(), store);
        await Assert.ThrowsAsync<IOException>(() => service.StartAsync(f.Profile));
        Assert.Null(new AdminPasswordStore(store).Read(f.Profile));
        Assert.Equal(0, runtime.Starts);
    }
    [Fact]
    public async Task ExplicitPasswordEditWinsOverRetainedPassword()
    {
        using var f = new Fixture(); var runtime = new Runtime();
        var store = new JsonStore(f.Root); new AdminPasswordStore(store).Remember(f.Profile, "old-fixture");
        await new MaintenanceService(runtime, new Steam(), new(), store).StartAsync(f.Profile);
        Assert.Equal("test-only", new AdminPasswordStore(new(f.Root)).Read(f.Profile));
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task PasswordPreparationNeverWritesOnlineOrUnverifiableServer(bool running)
    {
        using var f = new Fixture(); var store = new JsonStore(f.Root);
        new AdminPasswordStore(store).Remember(f.Profile, "retained-fixture");
        File.WriteAllText(f.Profile.ConfigPath, File.ReadAllText(f.Profile.ConfigPath).Replace("AdminPassword=test-only\n", ""));
        var original = File.ReadAllText(f.Profile.ConfigPath);
        var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = running, Accessible = running } };
        await Assert.ThrowsAsync<IOException>(() => new MaintenanceService(runtime, new Steam(), new(), store).StartAsync(f.Profile));
        Assert.Equal(original, File.ReadAllText(f.Profile.ConfigPath)); Assert.Equal(0, runtime.Starts);
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Runtime : IServerRuntime
    {
        public ServerSnapshot State = ServerSnapshot.Offline;
        public int Starts, Stops; public bool FailStop;
        public string? UnreadableId;
        public bool StopAfterInspection;
        public Task<ServerSnapshot> InspectAsync(ServerProfile p, CancellationToken t = default)
        {
            if (p.Id == UnreadableId) throw new IOException("Inspection failed.");
            var snapshot = State;
            if (StopAfterInspection) State = ServerSnapshot.Offline;
            return Task.FromResult(snapshot);
        }
        public Task StartAsync(ServerProfile p, CancellationToken t = default) { Starts++; State = State with { Running = true }; return Task.CompletedTask; }
        public Task StopAsync(ServerProfile p, CancellationToken t = default) { Stops++; if (FailStop) throw new IOException("Shutdown refused"); State = ServerSnapshot.Offline; return Task.CompletedTask; }
    }
    private sealed class Steam : ISteamClient
    {
        public string? Installed = "100", Available = "200"; public int Installs; public bool FailInstall;
        public string? InstalledBuild(ServerProfile p) => Installed;
        public Task<BuildStatus> CheckAsync(ServerProfile p, Action<string> log, CancellationToken t = default) => Task.FromResult(new BuildStatus(Installed, Available));
        public Task InstallAsync(ServerProfile p, bool repair, Action<string> log, CancellationToken t = default) { Installs++; if (FailInstall) throw new IOException("Network failure"); Installed = Available; return Task.CompletedTask; }
    }
    [Theory] [InlineData(null)] [InlineData(1)] [InlineData(5)]
    public async Task PlayersOrUnknownActivityDeferWithoutChangingServer(int? players)
    {
        using var f = new Fixture(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true, Players = players } }; var steam = new Steam();
        var service = new MaintenanceService(runtime, steam, new(), new(f.Root));
        Assert.StartsWith("Waiting", await service.UpdateAsync(f.Profile, true)); Assert.Equal(0, runtime.Stops); Assert.Equal(0, steam.Installs);
    }
    [Fact] public async Task UnknownInstalledBuildNeverTriggersInstall()
    {
        using var f = new Fixture(); var runtime = new Runtime(); var steam = new Steam { Installed = null };
        var service = new MaintenanceService(runtime, steam, new(), new(f.Root));
        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(f.Profile, true)); Assert.Equal(0, steam.Installs);
    }
    [Fact] public async Task EmptyWindowRequiresContinuousObservationAndResetsAfterSleep()
    {
        using var f = new Fixture(); var clock = new Clock(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } };
        var service = new MaintenanceService(runtime, new Steam(), new(), new(f.Root), clock);
        await service.ObserveAsync(f.Profile); Assert.NotNull(service.Deferral(f.Profile, runtime.State, clock.Now));
        for (var i = 0; i < 12; i++) { clock.Now = clock.Now.AddSeconds(5); await service.ObserveAsync(f.Profile); }
        Assert.Null(service.Deferral(f.Profile, runtime.State, clock.Now));
        clock.Now = clock.Now.AddMinutes(20); await service.ObserveAsync(f.Profile);
        Assert.NotNull(service.Deferral(f.Profile, runtime.State, clock.Now));
    }
    [Fact] public async Task OfflineUpdateBacksUpAndPreservesStoppedState()
    {
        using var f = new Fixture(); var runtime = new Runtime(); var steam = new Steam(); var engine = new BackupEngine();
        var service = new MaintenanceService(runtime, steam, engine, new(f.Root));
        Assert.Contains("200", await service.UpdateAsync(f.Profile)); Assert.Equal(1, steam.Installs); Assert.Equal(0, runtime.Starts); Assert.Single(engine.List(f.Profile));
    }
    [Fact] public async Task FailedObservationRestartsTheEmptyInterval()
    {
        using var f = new Fixture(); var clock = new Clock(); var steam = new Steam();
        var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } };
        var service = new MaintenanceService(runtime, steam, new(), new(f.Root), clock);
        for (var i = 0; i <= 12; i++) { await service.ObserveAsync(f.Profile); clock.Now = clock.Now.AddSeconds(5); }
        Assert.Null(service.Deferral(f.Profile, runtime.State, clock.Now));
        runtime.UnreadableId = f.Profile.Id;
        await Assert.ThrowsAsync<IOException>(() => service.ObserveAsync(f.Profile));
        runtime.UnreadableId = null;
        Assert.StartsWith("Waiting", await service.UpdateAsync(f.Profile, true));
        Assert.Equal(0, runtime.Stops);
        Assert.Equal(0, steam.Installs);
    }
    [Fact] public async Task ExternalStopDuringBackupNeverRestartsTheServer()
    {
        using var f = new Fixture(); var clock = new Clock(); var steam = new Steam();
        var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } };
        var service = new MaintenanceService(runtime, steam, new(), new(f.Root), clock);
        for (var i = 0; i <= 12; i++) { await service.ObserveAsync(f.Profile); clock.Now = clock.Now.AddSeconds(5); }
        runtime.StopAfterInspection = true;
        Assert.StartsWith("Waiting", await service.UpdateAsync(f.Profile, true));
        Assert.Single(new BackupEngine().List(f.Profile));
        Assert.Equal(0, runtime.Starts);
        Assert.Equal(0, runtime.Stops);
        Assert.Equal(0, steam.Installs);
    }
    [Fact] public async Task EmptyWindowUsesStableProcessIdentityButResetsForAReplacementProcess()
    {
        using var f = new Fixture(); var clock = new Clock(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } };
        var service = new MaintenanceService(runtime, new Steam(), new(), new(f.Root), clock);
        for (var i = 0; i <= 12; i++)
        {
            runtime.State = runtime.State with { Processes = [new(42, DateTime.UtcNow.AddTicks(i), f.Profile.Launcher, "same-kernel-start")] };
            await service.ObserveAsync(f.Profile); clock.Now = clock.Now.AddSeconds(5);
        }
        Assert.Null(service.Deferral(f.Profile, runtime.State, clock.Now));
        runtime.State = runtime.State with { Processes = [new(42, DateTime.UtcNow, f.Profile.Launcher, "new-kernel-start")] };
        await service.ObserveAsync(f.Profile);
        Assert.NotNull(service.Deferral(f.Profile, runtime.State, clock.Now));
    }
    [Fact] public async Task OnlineUpdateTakesStoppedBackupAndRestartsAfterVerification()
    {
        using var f = new Fixture(); var clock = new Clock(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } }; var steam = new Steam(); var engine = new BackupEngine();
        var service = new MaintenanceService(runtime, steam, engine, new(f.Root), clock);
        for (var i = 0; i <= 12; i++) { await service.ObserveAsync(f.Profile); clock.Now = clock.Now.AddSeconds(5); }
        await service.UpdateAsync(f.Profile, true);
        Assert.Equal(1, runtime.Stops); Assert.Equal(1, runtime.Starts); Assert.Equal(2, engine.List(f.Profile).Count);
    }
    [Fact] public async Task BackupFailurePreventsUpdate()
    {
        using var f = new Fixture(); var runtime = new Runtime(); var steam = new Steam(); var service = new MaintenanceService(runtime, steam, new(), new(f.Root));
        var empty = f.Profile with { InstallPath = Path.Combine(f.Root, "empty") };
        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(empty)); Assert.Equal(0, steam.Installs); Assert.Equal(0, runtime.Stops);
    }
    [Fact] public async Task ShutdownFailurePreventsUpdate()
    {
        using var f = new Fixture(); var clock = new Clock(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true }, FailStop = true }; var steam = new Steam();
        var service = new MaintenanceService(runtime, steam, new(), new(f.Root), clock);
        for (var i = 0; i <= 12; i++) { await service.ObserveAsync(f.Profile); clock.Now = clock.Now.AddSeconds(5); }
        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(f.Profile)); Assert.Equal(0, steam.Installs);
    }
    [Fact] public async Task InstallFailureLeavesServerStopped()
    {
        using var f = new Fixture(); var clock = new Clock(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } }; var steam = new Steam { FailInstall = true };
        var service = new MaintenanceService(runtime, steam, new(), new(f.Root), clock);
        for (var i = 0; i <= 12; i++) { await service.ObserveAsync(f.Profile); clock.Now = clock.Now.AddSeconds(5); }
        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(f.Profile)); Assert.False(runtime.State.Running); Assert.Equal(0, runtime.Starts);
    }
    [Fact] public async Task ConfigurationWriteRefusesOnlineServer()
    {
        using var f = new Fixture(); var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true } };
        var service = new MaintenanceService(runtime, new Steam(), new(), new(f.Root)); var original = File.ReadAllText(f.Profile.ConfigPath);
        await Assert.ThrowsAsync<IOException>(() => service.SaveConfigurationAsync(f.Profile, GameConfiguration.Read(f.Profile.ConfigPath))); Assert.Equal(original, File.ReadAllText(f.Profile.ConfigPath));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task StopAndRestartOfStoppedServerDoNotStartProcessesOrCreateBackups(bool restart)
    {
        using var f = new Fixture(); var runtime = new Runtime(); var engine = new BackupEngine();
        var service = new MaintenanceService(runtime, new Steam(), engine, new(f.Root));
        Assert.Equal("The server is already stopped.", await service.StopAsync(f.Profile, restart));
        Assert.Equal(0, runtime.Starts); Assert.Equal(0, runtime.Stops); Assert.Empty(engine.List(f.Profile));
    }
    [Theory] [InlineData(30)] [InlineData(60)] [InlineData(180)]
    public async Task GameUpdateScheduleHonorsSavedInterval(int minutes)
    {
        using var f = new Fixture(); var clock = new Clock(); var steam = new Steam { Available = "100" };
        var p = f.Profile with { AutoUpdate = true, UpdateMinutes = minutes };
        var service = new MaintenanceService(new Runtime(), steam, new(), new(f.Root), clock);
        await service.TickAsync([p]);
        Assert.Equal(clock.Now.AddMinutes(minutes), service.Schedule(p.Id).NextUpdate);
        clock.Now = clock.Now.AddMinutes(minutes); await service.TickAsync([p]);
        Assert.Equal(clock.Now.AddMinutes(minutes), service.Schedule(p.Id).NextUpdate);
        var reopened = new MaintenanceService(new Runtime(), steam, new(), new(f.Root), clock);
        Assert.Equal(service.Schedule(p.Id).NextUpdate, reopened.Schedule(p.Id).NextUpdate);
    }
    [Fact] public void OldShortIntervalsUseThirtyMinutesWithoutEnablingAutomation()
    {
        var p = System.Text.Json.JsonSerializer.Deserialize<ServerProfile>("{\"UpdateMinutes\":5}")!;
        Assert.Equal(30, p.UpdateMinutes); Assert.Equal(60, new ServerProfile().UpdateMinutes);
        Assert.False(p.AutoUpdate); Assert.False(p.AutoBackup);
    }
    [Fact] public async Task SchedulerPersistsDeadlinesAndRunsMissedBackupOnce()
    {
        using var f = new Fixture(); var clock = new Clock(); var p = f.Profile with { AutoBackup = true, BackupHours = 1 }; var engine = new BackupEngine();
        var service = new MaintenanceService(new Runtime(), new Steam(), engine, new(f.Root), clock);
        await service.TickAsync([p]); var due = service.Schedule(p.Id).NextBackup;
        clock.Now = clock.Now.AddDays(2);
        var reopened = new MaintenanceService(new Runtime(), new Steam(), engine, new(f.Root), clock);
        Assert.Equal(due, reopened.Schedule(p.Id).NextBackup);
        await reopened.TickAsync([p]); await reopened.TickAsync([p]); Assert.Single(engine.List(p));
    }
    [Fact] public async Task ScheduledBackupWaitsForKnownActivityAndIdleTicksDoNotRewriteDeadlines()
    {
        using var f = new Fixture(); var clock = new Clock(); var engine = new BackupEngine();
        var p = f.Profile with { AutoBackup = true, BackupHours = 1 };
        var runtime = new Runtime { State = ServerSnapshot.Offline with { Running = true, Players = null } };
        var service = new MaintenanceService(runtime, new Steam(), engine, new(f.Root), clock);
        await service.TickAsync([p]);
        await service.TickAsync([p]);
        Assert.False(File.Exists(Path.Combine(f.Root, "schedules.json.bak")));
        clock.Now = clock.Now.AddHours(1);
        await service.TickAsync([p]);
        Assert.Empty(engine.List(p));
        Assert.Equal("Deferred", Assert.Single(service.History.Snapshot()).Status);
        Assert.Equal(clock.Now.AddMinutes(5), service.Schedule(p.Id).NextBackup);
        runtime.State = ServerSnapshot.Offline;
        clock.Now = clock.Now.AddMinutes(5);
        await service.TickAsync([p]);
        Assert.Equal("Scheduled backup", Assert.Single(engine.List(p)).Manifest.Reason);
    }
    [Fact] public async Task InspectionFailureDoesNotBlockAnotherServersScheduledBackup()
    {
        using var f = new Fixture(); using var other = new Fixture();
        var clock = new Clock(); var engine = new BackupEngine();
        var first = f.Profile with { AutoBackup = true }; var second = other.Profile with { AutoBackup = true };
        var runtime = new Runtime { UnreadableId = first.Id };
        var service = new MaintenanceService(runtime, new Steam(), engine, new(f.Root), clock);
        await service.TickAsync([first, second]);
        clock.Now = clock.Now.AddDays(1);
        await service.TickAsync([first, second]);
        Assert.Empty(engine.List(first));
        Assert.Equal(clock.Now.AddMinutes(15), service.Schedule(first.Id).NextBackup);
        Assert.Single(engine.List(second));
    }
}
