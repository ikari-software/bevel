using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bevel.Core;
using Bevel.Core.Updates;
using Bevel.Pal.Abstractions;
using Bevel.TestSupport;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>What Taskbar Properties does with edits outside the settings blob, with failed saves, and with
/// changes made elsewhere while it is open.</summary>
[Collection("TaskbarTheme")]
public sealed class PropertySheetSystemEditsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bevel-properties-").FullName;
    private readonly SettingsService _settings;

    public PropertySheetSystemEditsTests()
    {
        _settings = new SettingsService(_dir);
        _settings.LoadAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _settings.Dispose();
        Directory.Delete(_dir, true);
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static OnboardingWindow Show(OnboardingWindow win)
    {
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return win;
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void Cancel_puts_the_login_entry_back(bool registered)
    {
        var session = new LoginSession { Enabled = registered };
        _settings.Current.RunAtLogin = registered;
        var win = Show(new OnboardingWindow(_settings, shellSession: session));
        win.RunAtLoginCheck.IsChecked = !registered;
        Settle.Until(() => session.Enabled != registered && win.ApplyBtn.IsEnabled, "login change");
        Click(win.CancelBtn);
        Settle.Until(() => !win.IsVisible, "cancel");
        Assert.Equal(registered, session.Enabled);
        Assert.Equal(registered, _settings.Current.RunAtLogin);
    }

    [AvaloniaFact]
    public void Cancel_after_Apply_keeps_the_applied_login_entry()
    {
        var session = new LoginSession();
        _settings.Current.RunAtLogin = false;
        var win = Show(new OnboardingWindow(_settings, shellSession: session));
        win.RunAtLoginCheck.IsChecked = true;
        Settle.Until(() => win.ApplyBtn.IsEnabled, "login change");
        Click(win.ApplyBtn);
        Settle.Until(() => !win.ApplyBtn.IsEnabled, "apply");
        Click(win.CancelBtn);
        Settle.Until(() => !win.IsVisible, "cancel");
        Assert.True(session.Enabled);
        Assert.True(_settings.Current.RunAtLogin);
    }

    [AvaloniaTheory]
    [InlineData(true)]    // Windows policy refuses the write
    [InlineData(false)]   // macOS reports no error and keeps its state
    public void A_refused_login_change_is_reported_and_the_box_shows_the_real_state(bool throws)
    {
        var session = new LoginSession { Refuse = true, Throws = throws };
        _settings.Current.RunAtLogin = false;
        var win = Show(new OnboardingWindow(_settings, shellSession: session));
        try
        {
            win.RunAtLoginCheck.IsChecked = true;
            Settle.Until(() => !string.IsNullOrEmpty(win.SaveStatus.Text) && win.RunAtLoginCheck.IsChecked == false, "refusal");
            Assert.False(_settings.Current.RunAtLogin);
            Assert.False(win.ApplyBtn.IsEnabled);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void A_failed_save_is_reported_instead_of_crashing()
    {
        var win = Show(new OnboardingWindow(new BrokenSettings(_settings)));
        try
        {
            foreach (var edit in new Action[]
            {
                () => win.RunAtLoginCheck.IsChecked = !win.RunAtLoginCheck.IsChecked,
                () => win.UpdateIntervalMinutes.Value = 90,
                () => win.WASNone.IsChecked = true,
                () => win.CrispBevelsCheck.IsChecked = true,
            })
            {
                win.SaveStatus.Text = "";
                edit();
                // An exception from an async void handler would surface here.
                Settle.Until(() => win.SaveStatus.Text == "Could not save. Try again.", "save error");
            }
        }
        finally
        {
            win.Close();
            Bevel.UI.ThemeOptions.ApplyCrispBevels(Application.Current!, false);
        }
    }

    [AvaloniaFact]
    public void Ticking_another_box_keeps_a_lock_set_from_the_taskbar_menu()
    {
        var win = Show(new OnboardingWindow(_settings));
        try
        {
            // Not announced, as when the change has not reached the dialog yet.
            _settings.Current.TaskbarLocked = true;
            win.ShowDesktopCheck.IsChecked = true;
            Settle.Until(() => _settings.Current.TaskbarShowDesktopButton && win.LockCheck.IsChecked == true, "save");
            Assert.True(_settings.Current.TaskbarLocked);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Cancel_undoes_crisp_bevels()
    {
        string theme = _settings.Current.ThemeId;
        var win = Show(new OnboardingWindow(_settings));
        win.CrispBevelsCheck.IsChecked = true;
        Settle.Until(() => win.ApplyBtn.IsEnabled, "crisp bevels");
        Assert.True(_settings.ThemeOverridesFor(theme).CrispBevels);
        Click(win.CancelBtn);
        Settle.Until(() => !win.IsVisible, "cancel");
        Assert.Null(_settings.ThemeOverridesFor(theme).CrispBevels);
    }

    [AvaloniaFact]
    public void Enter_accepts_and_Esc_cancels()
    {
        int rows = _settings.Current.TaskbarRows;
        foreach (var key in new[] { PhysicalKey.Escape, PhysicalKey.Enter })
        {
            var win = Show(new OnboardingWindow(_settings));
            win.RowsSlider.Value = rows + 1;
            Settle.Until(() => win.ApplyBtn.IsEnabled, "rows");
            win.KeyPressQwerty(key, RawInputModifiers.None);
            Settle.Until(() => !win.IsVisible, key.ToString());
            Assert.Equal(key == PhysicalKey.Enter ? rows + 1 : rows, _settings.Current.TaskbarRows);
        }
    }

    [AvaloniaFact]
    public void A_catalog_refresh_keeps_the_app_chosen_to_pin()
    {
        var env = new StubAppEnvironment(new InstalledApp("a", "Alpha", null), new InstalledApp("b", "Beta", null));
        using var model = new ShellModel(null, env, null, usage: TestUsage.Scratch());
        model.StartProgramsAsync();
        Settle.Until(() => model.Programs.Count == 2, "installed apps");
        using var bar = new TaskbarViewModel(model, new StartMenuViewModel(model), settings: _settings);
        var win = new OnboardingWindow(_settings);
        win.SetToolbarPrograms(model, bar);
        try
        {
            win.PinPrograms.SelectedIndex = win.ToolPrograms.SelectedIndex = 1;
            win.RefreshPrograms();
            Assert.Equal("Beta", win.PinPrograms.SelectedItem);
            Assert.Equal("Beta", win.ToolPrograms.SelectedItem);
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public void Updates_section_says_when_this_copy_does_not_update_itself(bool? canApply)
    {
        var win = Show(new OnboardingWindow(_settings, updates: canApply is { } can ? new Updater(can) : null));
        try
        {
            Settle.Until(() => win.UpdateIntervalRow.IsVisible == (canApply == true), "update support");
            Assert.Equal(canApply != true, win.DownloadPageBtn.IsVisible);
            Assert.Contains(canApply == true ? "Update checks run every" : "does not update itself", win.UpdateStatusText.Text);
        }
        finally { win.Close(); }
    }

    [Fact]
    public void Moving_with_arrows_avoids_the_keys_macOS_keeps()
    {
        Assert.Equal((KeyModifiers.Alt, "Option"), TaskbarShortcuts.MoveFor(mac: true));
        Assert.Equal((KeyModifiers.Control, "Ctrl"), TaskbarShortcuts.MoveFor(mac: false));
    }

    private sealed class Updater(bool canApply) : IUpdatePreparer
    {
        public bool CanApply => canApply;
        public UpdateAvailability? Pending => null;
        public ValueTask<bool> PrepareAsync(string feedUrl, CancellationToken ct) => ValueTask.FromResult(false);
    }

    private sealed class LoginSession : IShellSession
    {
        public volatile bool Enabled;
        public bool Refuse, Throws;
        public Capabilities Capabilities => Capabilities.None;
        public ValueTask<bool> IsRegisteredAsShellAsync(CancellationToken ct = default) => ValueTask.FromResult(false);
        public Task RegisterAsShellAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task UnregisterAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SetRunAtLoginAsync(bool enabled, CancellationToken ct = default)
        {
            if (Refuse && Throws) throw new UnauthorizedAccessException();
            if (!Refuse) Enabled = enabled;
            return Task.CompletedTask;
        }
        public ValueTask<bool> IsRunAtLoginEnabledAsync(CancellationToken ct = default) => ValueTask.FromResult(Enabled);
        public Task LogOutAsync(LogoutKind kind, CancellationToken ct = default) => Task.CompletedTask;
        public event EventHandler? SessionChanged { add { } remove { } }
    }

    /// <summary>Readable settings whose owner cannot be reached, as during a core restart.</summary>
    private sealed class BrokenSettings(ISettingsService inner) : ISettingsService
    {
        public void Dispose() { }
        private static Task Fail() => Task.FromException(new IOException("core is restarting"));
        public BevelSettings Current => inner.Current;
        public int Version => inner.Version;
        public ThemeOverrides ThemeOverridesFor(string themeId) => inner.ThemeOverridesFor(themeId);
        public event Action? Changed { add { } remove { } }
        public Task LoadAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken ct = default) => Fail();
        public Task UpdateAsync(Action<BevelSettings> update, CancellationToken ct = default) => Fail();
        public Task UpdateThemeOverridesAsync(string themeId, Action<ThemeOverrides> update, CancellationToken ct = default) => Fail();
        public Task<bool> ReloadIfChangedAsync(CancellationToken ct = default) => Task.FromResult(false);
        public string SnapshotJson() => inner.SnapshotJson();
        public Task ApplyPatchJsonAsync(string patchJson, CancellationToken ct = default) => Fail();
    }
}
