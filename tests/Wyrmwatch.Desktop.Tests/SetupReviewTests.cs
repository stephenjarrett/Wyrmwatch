using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Wyrmwatch.Core;
using Wyrmwatch.Desktop;

namespace Wyrmwatch.Desktop.Tests;

public class SetupReviewTests : IsolatedDesktopTest
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacedSaveRequiresFreshConfirmationBeforeReview(bool revisitAccess)
    {
        var root = Program.DataDirectory;
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "World.sav");
        // Minimal SAVE with INFO and GLOB chunks. Change only the GLOB payload.
        byte[] bytes = [
            .. "SAVE"u8, 32, 0, 0, 0,
            .. "INFO"u8, 4, 0, 0, 0, 1, 0, 0, 0,
            .. "GLOB"u8, 12, 0, 0, 0, .. new byte[12]
        ];
        File.WriteAllBytes(path, bytes);
        var stamp = File.GetLastWriteTimeUtc(path);
        var imports = 0;
        var dialog = new CreateServerDialog([], (_, _) => throw new InvalidOperationException(), root,
            (_, _, _) => { imports++; return Task.CompletedTask; });
        dialog.Show();
        try
        {
            Field<TextBox>(dialog, "CreateOwnerId").Text = "owner";
            var source = Field<TextBox>(dialog, "ImportWorldSource");
            source.Text = path;
            var stopped = Field<CheckBox>(dialog, "ImportSourceStopped");
            stopped.IsChecked = true;
            await dialog.AdvanceAsync();
            if (revisitAccess)
            {
                await dialog.AdvanceAsync();
                Field<Button>(dialog, "CreateBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Assert.True(Field<TextBox>(dialog, "CreateFolderName").IsEffectivelyVisible);
            bytes[^1] = 2;
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, stamp);
            await dialog.AdvanceAsync();
            Assert.True(source.IsFocused);
            Assert.False(stopped.IsChecked);
            Assert.Contains("changed", Field<TextBlock>(dialog, "ImportWorldSourceError").Text);
            Assert.Equal(0, imports);
            stopped.IsChecked = true;
            await dialog.AdvanceAsync();
            await dialog.AdvanceAsync();
            Assert.Equal(path, Field<TextBlock>(dialog, "ReviewSourcePath").Text);
            await dialog.AdvanceAsync();
            Assert.Equal(1, imports);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { dialog.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("CreateWorldPassword", "   ")]
    [InlineData("CreateAdminPassword", " secret")]
    [InlineData("CreateWorldPassword", "secret ")]
    public async Task PasswordValidationStaysOnAccessAndRemasksOnNavigation(string field, string value)
    {
        var dialog = new CreateServerDialog([], (_, _) => throw new InvalidOperationException(), Program.DataDirectory);
        dialog.Show();
        try
        {
            Field<TextBox>(dialog, "CreateOwnerId").Text = "owner";
            await dialog.AdvanceAsync();
            var input = Field<TextBox>(dialog, field);
            input.Text = value;
            await dialog.AdvanceAsync();
            Assert.True(input.IsFocused);
            Assert.True(Field<TextBlock>(dialog, field + "Error").IsEffectivelyVisible);
            Assert.Equal(value, input.Text);
            input.Text = "two words";
            var reveal = Field<CheckBox>(dialog, "CreateRevealPasswords");
            reveal.IsChecked = true;
            Assert.Equal('\0', input.PasswordChar);
            await dialog.AdvanceAsync();
            Assert.True(Field<StackPanel>(dialog, "CreateStructuredReview").IsEffectivelyVisible);
            Field<Button>(dialog, "CreateBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(reveal.IsChecked);
            Assert.Equal('●', input.PasswordChar);
            Assert.Equal("two words", input.Text);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void GameSettingsFocusThePasswordWithSurroundingWhitespace()
    {
        var window = new MainWindow();
        window.Show();
        try
        {
            var model = (WorkspaceModel)window.DataContext!;
            var profile = new ServerProfile { InstallPath = Path.Combine(Program.DataDirectory, "managed"), BackupPath = Path.Combine(Program.DataDirectory, "backups") };
            model.Profiles.Add(profile); model.SelectedProfile = profile; model.SyncRows();
            window.ShowPage(WorkspacePage.ServerSettings);
            var values = new Dictionary<string, string>
            {
                ["OwnerId"] = "owner", ["ServerName"] = "Server", ["DefaultWorldName"] = "World",
                ["AdminPassword"] = "private", ["WorldPassword"] = "", ["Port"] = "7777"
            };
            foreach (var key in new[] { "AdminPassword", "WorldPassword" })
            {
                var input = Field<TextBox>(window, key);
                input.Text = values[key] = "private ";
                Assert.False(window.ValidateGameFields(values));
                Assert.True(input.IsFocused);
                var error = Field<TextBlock>(window, "ConfigurationValidationError");
                Assert.True(error.IsEffectivelyVisible);
                Assert.DoesNotContain("private", error.Text);
                input.Text = values[key] = "two words";
                Assert.True(window.ValidateGameFields(values));
                Assert.False(error.IsVisible);
            }
            Assert.False(Directory.Exists(profile.InstallPath));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task InvalidReceiptReturnsToStorageWithoutOverwritingPreparedFiles()
    {
        var root = Program.DataDirectory;
        var path = Path.Combine(root, "WyrmwatchServers", "my-dragonwilds-server");
        var actions = new PreparedSetupActions(
            _ => Task.FromResult<IReadOnlyList<PreparedSetupCandidate>>([]),
            (_, _) => throw new IOException("Receipt mismatch"),
            (_, _) => throw new InvalidOperationException());
        var dialog = new CreateServerDialog([], (_, _) => throw new InvalidOperationException(), root, preparedActions: actions);
        dialog.Show();
        try
        {
            Field<TextBox>(dialog, "CreateOwnerId").Text = "owner";
            await dialog.AdvanceAsync();
            await dialog.AdvanceAsync();
            Assert.True(Field<StackPanel>(dialog, "CreateStructuredReview").IsEffectivelyVisible);
            Directory.CreateDirectory(path);
            var receipt = Path.Combine(path, ManagedSetupRecovery.ReceiptFileName);
            File.WriteAllText(receipt, "preserve");
            await dialog.AdvanceAsync();
            var storage = Field<TextBox>(dialog, "CreateFolderName");
            Assert.True(storage.IsFocused);
            Assert.Contains("Receipt mismatch", Field<TextBlock>(dialog, "CreateFolderNameError").Text);
            Assert.Equal("preserve", File.ReadAllText(receipt));
            Assert.Null(dialog.CompletedProfile);
        }
        finally { dialog.Close(); }
    }

    [AvaloniaFact]
    public void FailedPreparedSetupCheckCanBeRetriedWithoutReopening()
    {
        var path = Path.Combine(Program.DataDirectory, "WyrmwatchServers", "prepared");
        var attempts = 0;
        var actions = new PreparedSetupActions(
            _ => Task.FromResult<IReadOnlyList<PreparedSetupCandidate>>([new(path, "Prepared", "prepared", "create", "id")]),
            (_, _) => { attempts++; throw new IOException("Fixture unavailable"); },
            (_, _) => throw new InvalidOperationException());
        var dialog = new CreateServerDialog([], (_, _) => throw new InvalidOperationException(), Program.DataDirectory, preparedActions: actions);
        dialog.Show();
        try
        {
            var picker = Field<ComboBox>(dialog, "PreparedSetupPicker");
            picker.SelectedIndex = 0;
            Assert.Equal(-1, picker.SelectedIndex);
            Assert.Contains("Fixture unavailable", Field<TextBlock>(dialog, "CreateMessage").Text);
            picker.SelectedIndex = 0;
            Assert.Equal(2, attempts);
            Assert.Null(dialog.CompletedProfile);
        }
        finally { dialog.Close(); }
    }

    private static T Field<T>(Window dialog, string name) where T : Control =>
        dialog.GetLogicalDescendants().OfType<T>().Single(c => c.Name == name);
}
