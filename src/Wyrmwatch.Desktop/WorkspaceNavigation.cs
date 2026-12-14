using Avalonia.Controls;

namespace Wyrmwatch.Desktop;

public partial class MainWindow
{
    private readonly Dictionary<WorkspacePage, (ListBoxItem Link, Control View, string Title)> pages = [];
    private WorkspacePage currentPage;
    private WorkspacePage serverTab = WorkspacePage.Servers;

    private void InitializeNavigation()
    {
        pages.Add(WorkspacePage.Servers, (OverviewLink, ServersPage, "Overview"));
        pages.Add(WorkspacePage.Resources, (ResourcesLink, ResourcesPage, "Resources"));
        pages.Add(WorkspacePage.GameLog, (GameLogLink, GameLogPage, "Game log"));
        pages.Add(WorkspacePage.Backups, (BackupsLink, BackupsPage, "Backups"));
        pages.Add(WorkspacePage.Automation, (AutomationLink, AutomationPage, "Automation"));
        pages.Add(WorkspacePage.ServerSettings, (ServerSettingsLink, ServerSettingsPage, "Server settings"));
        pages.Add(WorkspacePage.AppSettings, (AppSettingsLink, SettingsPage, "App settings"));
        pages.Add(WorkspacePage.AppUpdates, (AppUpdatesLink, UpdatesPage, "App updates"));
        pages.Add(WorkspacePage.Activity, (ActivityLink, ActivityPage, "Activity"));
        pages.Add(WorkspacePage.Help, (HelpLink, HelpPage, "Help & diagnostics"));
        foreach (var (page, entry) in pages) entry.Link.Tag = page;
        ShowPage(WorkspacePage.Servers);
    }

    private void ResizeNavigation(object? sender, SizeChangedEventArgs e)
    {
        if (sender is ListBox tabs) tabs.Classes.Set("compact", e.NewSize.Width < 810);
    }

    private void Navigate(object? sender, SelectionChangedEventArgs e)
    {
        if (e.AddedItems.OfType<ListBoxItem>().FirstOrDefault()?.Tag is WorkspacePage page && page != currentPage)
            ShowPage(page);
    }

    internal void ShowPage(WorkspacePage page)
    {
        var (link, view, _) = pages[page];
        var serverPage = Navigation.Items.Contains(link);
        if (serverPage && !model.HasServer && page != WorkspacePage.Servers)
        {
            ShowPage(WorkspacePage.Servers);
            return;
        }

        if (currentPage != page)
        {
            pages[currentPage].View.IsVisible = false;
            PageScroll.Offset = default;
        }
        currentPage = page;
        model.IsServerPage = serverPage;
        if (serverPage)
        {
            serverTab = page;
            AppNavigation.SelectedItem = null;
            Navigation.SelectedItem = link;
        }
        else AppNavigation.SelectedItem = link;
        view.IsVisible = true;
        UpdatePageTitle();
        if (page == WorkspacePage.GameLog) _ = RefreshServerLogAsync();
    }

    private void UpdatePageTitle() => model.PageTitle = currentPage == WorkspacePage.Servers && !model.HasServer
        ? Localization.Text("Servers") : Localization.Text(pages[currentPage].Title);

    private async void ServerRowSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (!ready || changingProfile || e.AddedItems.OfType<ServerRow>().FirstOrDefault() is not { } row ||
            row == model.HighlightedServer) return;
        if (row.Id == model.SelectedProfile?.Id)
        {
            ShowPage(serverTab);
            return;
        }
        await SwitchServerAsync(row.Id, serverTab);
    }

    private async Task<bool> SwitchServerAsync(string id, WorkspacePage page)
    {
        var target = model.Profiles.FirstOrDefault(profile => profile.Id == id);
        if (target is null || !model.CanManage)
        {
            model.Refresh(nameof(model.HighlightedServer));
            if (model.Busy) model.Notice = "Wait for the current operation to finish before switching servers.";
            return false;
        }
        if (HasUnsavedServerChanges())
        {
            model.Refresh(nameof(model.HighlightedServer));
            if (!await Confirm(Localization.Text("Discard unsaved changes?"),
                    $"Switching to {target.Name} will discard unsaved settings for {model.ServerName}. Cancel to keep editing.",
                    Localization.Text("Discard and switch")) || !model.CanManage) return false;
        }

        model.SelectedProfile = target;
        settings = settings with { SelectedServerId = id };
        LoadProfile();
        ShowPage(page);
        PageScroll.Offset = default;
        model.Notice = "";
        model.Announce($"{model.ServerName}. {model.PageTitle}.");
        try { await SaveSettingsAsync(); }
        catch (Exception error)
        {
            if (model.SelectedProfile?.Id == id)
                model.ReportError($"Opened {target.Name}, but could not save the selection for next time.", error.Message, owner: id);
        }
        if (model.SelectedProfile?.Id != id) return false;
        try { await RefreshServersAsync(); }
        catch (Exception error)
        {
            if (model.SelectedProfile?.Id == id)
                model.ReportError($"Could not check {target.Name}.", error.Message, "Refresh", "Check server state", id);
        }
        return model.SelectedProfile?.Id == id;
    }

    private bool HasUnsavedServerChanges()
    {
        if (model.SelectedProfile is not { } p) return false;
        return ProfileName.Text != p.Name || BackupFolder.Text != p.BackupPath ||
               AutoUpdate.IsChecked != p.AutoUpdate || UpdateInterval.Value != p.UpdateMinutes ||
               AutoBackup.IsChecked != p.AutoBackup || BackupInterval.Value != p.BackupHours ||
               Retention.Value != p.RetainBackups || UseWindow.IsChecked != p.UseMaintenanceWindow ||
               WindowStart.Text != p.WindowStart.ToString("HH:mm") || WindowEnd.Text != p.WindowEnd.ToString("HH:mm") ||
               (savedConfiguration is not null && ConfigurationValues().Any(field => savedConfiguration[field.Key] != field.Value));
    }
}
