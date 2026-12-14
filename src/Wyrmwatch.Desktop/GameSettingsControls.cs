using Wyrmwatch.Core;

namespace Wyrmwatch.Desktop;

public partial class MainWindow
{
    private int configurationVersion;
    private Dictionary<string, string>? savedConfiguration;
    private Dictionary<string, string> ConfigurationValues() => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["OwnerId"] = OwnerId.Text ?? "",
        ["ServerName"] = GameServerName.Text ?? "",
        ["DefaultWorldName"] = WorldName.Text ?? "",
        ["AdminPassword"] = AdminPassword.Text ?? "",
        ["WorldPassword"] = WorldPassword.Text ?? "",
        ["Port"] = ((int)(GamePort.Value ?? 7777)).ToString()
    };

    private async Task LoadConfigurationAsync(ServerProfile profile, int version)
    {
        bool Current() => version == configurationVersion && !closing.IsCancellationRequested && model.SelectedProfile?.Id == profile.Id;
        try
        {
            var values = await Task.Run(() =>
            {
                SafePaths.NoLinks(profile.ConfigPath);
                var config = GameConfiguration.Read(profile.ConfigPath);
                if (string.IsNullOrWhiteSpace(config.GetValueOrDefault("AdminPassword")))
                {
                    try { config["AdminPassword"] = new AdminPasswordStore(store).Read(profile) ?? ""; }
                    catch (IOException)
                    {
                        // A Windows service can protect the password under its own account.
                        return null;
                    }
                }
                return config;
            }, closing.Token);
            if (!Current()) return;
            values ??= await service!.GetAsync<Dictionary<string, string>>($"admin/servers/{Uri.EscapeDataString(profile.Id)}/configuration", closing.Token);
            if (!Current()) return;
            OwnerId.Text = values.GetValueOrDefault("OwnerId", "");
            GameServerName.Text = values.GetValueOrDefault("ServerName", "");
            WorldName.Text = values.GetValueOrDefault("DefaultWorldName", "");
            AdminPassword.Text = values.GetValueOrDefault("AdminPassword", "");
            WorldPassword.Text = values.GetValueOrDefault("WorldPassword", "");
            if (int.TryParse(values.GetValueOrDefault("Port"), out var port)) GamePort.Value = port;
            savedConfiguration = ConfigurationValues();
            ConfigurationFields.IsEnabled = true;
            ConfigurationLoadError.IsVisible = false;
        }
        catch (Exception error)
        {
            if (!Current()) return;
            ConfigurationLoadError.IsVisible = true;
            ConfigurationLoadMessage.Text = "Could not load this server’s settings. " + error.Message;
        }
    }

    private async void RetryConfiguration(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (model.SelectedProfile is not { } profile || Program.Demo) return;
        ConfigurationLoadError.IsVisible = false;
        await LoadConfigurationAsync(profile, ++configurationVersion);
    }
}
