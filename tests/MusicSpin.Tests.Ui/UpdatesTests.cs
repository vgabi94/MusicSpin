using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using MusicSpin.App;
using MusicSpin.App.Services;
using MusicSpin.App.Theming;
using MusicSpin.App.ViewModels;
using MusicSpin.App.Views;
using MusicSpin.Core.Hosting;
using MusicSpin.Core.Settings;
using MusicSpin.Core.Updates;
using MusicSpin.Tests.Shared;
using MusicSpin.Tests.Ui.Harness;

namespace MusicSpin.Tests.Ui;

/// <summary>
/// Update checking, Settings › Updates, the sidebar Install update button and the confirmation dialog:
/// startup/manual flows, persistence, confirmation/cancellation, error paths, themes and snapshots.
/// </summary>
public sealed class UpdatesTests
{
    private static readonly AppVersion CurrentVer = AppVersion.Parse("1.1.0");
    private static readonly AppVersion NewVer = AppVersion.Parse("1.2.0");

    private static UpdateRelease SampleRelease(string version = "1.2.0")
    {
        var parsed = AppVersion.Parse(version);
        var tag = $"v{version}";
        return new UpdateRelease(
            parsed,
            tag,
            UpdatePlatform.ReleaseTagUri(tag),
            new UpdateAsset($"musicspin-{version}-win-x64.tar.gz", new Uri($"https://github.com/vgabi94/MusicSpin/releases/download/{tag}/musicspin-{version}-win-x64.tar.gz"), 1024),
            new UpdateAsset("SHA256SUMS.txt", new Uri($"https://github.com/vgabi94/MusicSpin/releases/download/{tag}/SHA256SUMS.txt"), 128),
            new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero));
    }

    private static async Task<AppHarness> OpenAsync(
        StubUpdateService updates,
        AppTheme theme = AppTheme.Dark,
        AppSettings? settings = null,
        bool initialize = true)
    {
        var library = new StubLibrary();
        library.Albums.AddRange(Enumerable.Range(0, 6).Select(StubLibrary.Album));
        return await AppHarness.OpenAsync(new AppOptions
        {
            Scripted = true,
            Theme = theme,
            Library = library,
            Covers = new StubCovers(),
            Settings = settings ?? new AppSettings(),
            Updates = updates,
            Initialize = initialize,
        });
    }

    private static T Find<T>(AppHarness app, string name)
        where T : Control => Gui.Find<T>(app.Window, name);

    [AvaloniaFact]
    public async Task Startup_check_is_non_blocking_and_shows_sidebar_button_directly_above_Settings()
    {
        var gate = new TaskCompletionSource<UpdateCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer) { CheckHandler = _ => gate.Task };

        await using var app = await OpenAsync(updates);
        // InitializeAsync already completed while the update check is still in flight.
        Assert.Equal(1, updates.CheckCalls);
        Assert.Equal(UpdateCheckState.Checking, app.ViewModel.Updates.CheckState);
        Assert.False(Find<Button>(app, "InstallUpdateButton").IsVisible);

        gate.SetResult(new UpdateCheckResult(true, CurrentVer, release, app.Time.GetUtcNow()));
        await Gui.UntilAsync(() => app.ViewModel.Updates.ShowSidebarInstallButton, "sidebar Install update visible");
        Gui.Settle();

        var installButton = Find<Button>(app, "InstallUpdateButton");
        var settingsButton = Find<Button>(app, "SettingsButton");
        Assert.True(installButton.IsVisible);
        var installBounds = Gui.BoundsIn(app.Window, installButton);
        var settingsBounds = Gui.BoundsIn(app.Window, settingsButton);
        Assert.True(installBounds.Bottom < settingsBounds.Top, "Install update must sit directly above Settings");
        Assert.Equal("1.2.0", app.ViewModel.Updates.AvailableVersionText);

        app.ShowSettingsPage("Updates");
        app.ViewModel.Settings.Open();
        Gui.Settle();
        Assert.Equal("MusicSpin 1.2.0 is available", Find<TextBlock>(app, "UpdateStatusTitle").Text);
        Assert.Equal("Select Install update above Settings in the sidebar.", Find<TextBlock>(app, "UpdateStatusNote").Text);
        Assert.Equal("Release notes", Find<Button>(app, "UpdateActionButton").Content);
        Assert.True(Find<ToggleButton>(app, "CheckAtStartup").IsChecked);

        Gui.Click(app.Window, Find<Button>(app, "UpdateActionButton"));
        Assert.Equal([release.HtmlUrl], updates.OpenedUrls);
    }

    [AvaloniaFact]
    public async Task Up_to_date_hides_sidebar_button_and_shows_Check_now_with_timestamp()
    {
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(false, CurrentVer, null, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };

        await using var app = await OpenAsync(updates);
        await Gui.UntilAsync(() => app.ViewModel.Updates.CheckState == UpdateCheckState.UpToDate, "up to date");
        Gui.Settle();

        Assert.False(Find<Button>(app, "InstallUpdateButton").IsVisible);
        Assert.Equal(app.Time.GetUtcNow(), new SettingsStore(app.Data).Load().LastUpdateCheckUtc);

        app.ShowSettingsPage("Updates");
        app.ViewModel.Settings.Open();
        Gui.Settle();
        Assert.Equal("MusicSpin is up to date", Find<TextBlock>(app, "UpdateStatusTitle").Text);
        Assert.Equal("Version 1.1.0 · Checked just now", Find<TextBlock>(app, "UpdateStatusNote").Text);
        Assert.Equal("Check now", Find<Button>(app, "UpdateActionButton").Content);

        app.ViewModel.Settings.Close();
        app.Time.Advance(TimeSpan.FromDays(1));
        app.ViewModel.Settings.Open();
        Gui.Settle();
        Assert.Equal("Version 1.1.0 · Checked yesterday", Find<TextBlock>(app, "UpdateStatusNote").Text);
    }

    [AvaloniaFact]
    public async Task Startup_checks_disabled_never_checks_at_startup_and_never_shows_sidebar_button()
    {
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };
        var yesterday = new DateTimeOffset(2025, 12, 31, 12, 0, 0, TimeSpan.Zero);

        await using var app = await OpenAsync(updates, settings: new AppSettings
        {
            CheckForUpdatesAtStartup = false,
            LastUpdateCheckUtc = yesterday,
        });

        Assert.Equal(0, updates.CheckCalls);
        Assert.False(Find<Button>(app, "InstallUpdateButton").IsVisible);

        app.ShowSettingsPage("Updates");
        app.ViewModel.Settings.Open();
        Gui.Settle();
        Assert.Equal("MusicSpin 1.1.0", Find<TextBlock>(app, "UpdateStatusTitle").Text);
        Assert.Equal("Last checked yesterday", Find<TextBlock>(app, "UpdateStatusNote").Text);
        Assert.Equal("Check now", Find<Button>(app, "UpdateActionButton").Content);
        Assert.Equal("When off, updates appear only here in Settings.", Find<TextBlock>(app, "StartupCheckNote").Text);
        Assert.False(Find<ToggleButton>(app, "CheckAtStartup").IsChecked);

        // Manual check finds the update, yet sidebar button remains hidden.
        Gui.Click(app.Window, Find<Button>(app, "UpdateActionButton"));
        await Gui.UntilAsync(() => app.ViewModel.Updates.CheckState == UpdateCheckState.Available, "manual check found update");
        Gui.Settle();

        Assert.Equal(1, updates.CheckCalls);
        Assert.False(Find<Button>(app, "InstallUpdateButton").IsVisible);
        Assert.Equal("MusicSpin 1.2.0 is available", Find<TextBlock>(app, "UpdateStatusTitle").Text);
        Assert.Equal("Installed version 1.1.0", Find<TextBlock>(app, "UpdateStatusNote").Text);
        Assert.Equal("Install update", Find<Button>(app, "UpdateActionButton").Content);

        // Enabling startup checks persists, reveals the sidebar button, and switches Settings action to Release notes.
        Gui.Click(app.Window, Find<ToggleButton>(app, "CheckAtStartup"));
        Gui.Settle();
        Assert.True(new SettingsStore(app.Data).Load().CheckForUpdatesAtStartup);
        Assert.True(app.ViewModel.Updates.ShowSidebarInstallButton);
        Assert.True(Find<Button>(app, "InstallUpdateButton").IsVisible);
        Assert.Equal("Release notes", Find<Button>(app, "UpdateActionButton").Content);

        // Disabling startup checks again hides the sidebar button immediately.
        Gui.Click(app.Window, Find<ToggleButton>(app, "CheckAtStartup"));
        Gui.Settle();
        Assert.False(new SettingsStore(app.Data).Load().CheckForUpdatesAtStartup);
        Assert.False(app.ViewModel.Updates.ShowSidebarInstallButton);
        Assert.False(Find<Button>(app, "InstallUpdateButton").IsVisible);
        Assert.Equal("Install update", Find<Button>(app, "UpdateActionButton").Content);
    }

    [AvaloniaFact]
    public async Task Confirmation_dialog_from_sidebar_shows_details_respects_Cancel_and_installs_only_on_confirmation()
    {
        var release = SampleRelease();
        var prepareGate = new TaskCompletionSource<PreparedUpdate>(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
            PrepareHandler = (rel, progress, ct) =>
            {
                progress?.Report(new UpdateProgress(UpdateStage.Downloading, 0.42));
                return prepareGate.Task.WaitAsync(ct);
            },
        };

        await using var app = await OpenAsync(updates);
        await Gui.UntilAsync(() => app.ViewModel.Updates.ShowSidebarInstallButton, "sidebar button shown");
        Gui.Settle();

        var restartRequested = false;
        app.ViewModel.RestartRequested += (_, _) => restartRequested = true;

        Gui.Click(app.Window, Find<Button>(app, "InstallUpdateButton"));
        Gui.Settle();

        Assert.True(app.ViewModel.Updates.Confirm.IsOpen);
        Assert.Equal(0, updates.PrepareCalls); // never installs automatically
        Assert.Equal("Install MusicSpin 1.2.0?", Find<TextBlock>(app, "UpdateConfirmTitle").Text);
        Assert.Contains("version 1.1.0", Find<TextBlock>(app, "UpdateConfirmBody").Text, StringComparison.Ordinal);
        Assert.False(app.ViewModel.SpaceCommand.CanExecute(null)); // shortcuts disabled while dialog is open

        Gui.Click(app.Window, Find<Button>(app, "ViewReleaseLink"));
        Assert.Equal([release.HtmlUrl], updates.OpenedUrls);

        // Cancel closes without downloading.
        Gui.Click(app.Window, Find<Button>(app, "CancelUpdate"));
        Gui.Settle();
        Assert.False(app.ViewModel.Updates.Confirm.IsOpen);
        Assert.Equal(0, updates.PrepareCalls);
        Assert.False(restartRequested);

        // Reopen and confirm installation.
        Gui.Click(app.Window, Find<Button>(app, "InstallUpdateButton"));
        Gui.Settle();
        Gui.Click(app.Window, Find<Button>(app, "ConfirmInstallUpdate"));
        await Gui.UntilAsync(() => app.ViewModel.Updates.Confirm.InstallState == UpdateInstallState.Downloading, "downloading");
        Gui.Settle();
        Assert.Contains("42%", Find<TextBlock>(app, "UpdateProgressText").Text, StringComparison.Ordinal);
        Assert.False(Find<Button>(app, "ConfirmInstallUpdate").IsEffectivelyEnabled);

        var tempStaging = TempDir.Create("ui-update-stage");
        var prepared = new PreparedUpdate(release, tempStaging, tempStaging, app.Root);
        prepareGate.SetResult(prepared);

        await Gui.UntilAsync(() => restartRequested, "restart requested");
        Assert.Equal(1, updates.InstallCalls);
        Assert.Equal(1, app.Scripted!.Count("quit"));
        Assert.False(Directory.Exists(tempStaging)); // staging cleaned up when not handed off to an external helper
    }

    [AvaloniaFact]
    public async Task Confirmation_dialog_over_Settings_closes_first_on_Escape_leaving_Settings_open()
    {
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };

        await using var app = await OpenAsync(updates, settings: new AppSettings { CheckForUpdatesAtStartup = false });
        app.ShowSettingsPage("Updates");
        app.ViewModel.Settings.Open();
        Gui.Settle();

        Gui.Click(app.Window, Find<Button>(app, "UpdateActionButton"));
        await Gui.UntilAsync(() => app.ViewModel.Updates.CheckState == UpdateCheckState.Available, "found");
        Gui.Settle();

        Gui.Click(app.Window, Find<Button>(app, "UpdateActionButton")); // Install update
        Gui.Settle();
        Assert.True(app.ViewModel.Settings.IsOpen);
        Assert.True(app.ViewModel.Updates.Confirm.IsOpen);

        Gui.Press(app.Window, Key.Escape, PhysicalKey.Escape);
        Assert.False(app.ViewModel.Updates.Confirm.IsOpen);
        Assert.True(app.ViewModel.Settings.IsOpen); // Settings stays open underneath
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Cancelling_during_download_aborts_cleanly_without_installing()
    {
        var release = SampleRelease();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
            PrepareHandler = async (_, _, ct) =>
            {
                using var _ = ct.Register(() => cancelled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("unreachable");
            },
        };

        await using var app = await OpenAsync(updates);
        await Gui.UntilAsync(() => app.ViewModel.Updates.ShowSidebarInstallButton, "sidebar button");

        Gui.Click(app.Window, Find<Button>(app, "InstallUpdateButton"));
        Gui.Click(app.Window, Find<Button>(app, "ConfirmInstallUpdate"));
        await Gui.UntilAsync(() => app.ViewModel.Updates.Confirm.InstallState == UpdateInstallState.Downloading, "downloading");

        Gui.Click(app.Window, Find<Button>(app, "CancelUpdate"));
        await cancelled.Task;
        Gui.Settle();

        Assert.False(app.ViewModel.Updates.Confirm.IsOpen);
        Assert.Equal(0, updates.InstallCalls);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Network_check_failure_shows_no_banner_and_allows_Try_again()
    {
        var shouldFail = true;
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => shouldFail
                ? Task.FromException<UpdateCheckResult>(new UpdateException(UpdateFailureKind.Network, "Check your connection and try again."))
                : Task.FromResult(new UpdateCheckResult(false, CurrentVer, null, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };

        await using var app = await OpenAsync(updates);
        await Gui.UntilAsync(() => app.ViewModel.Updates.CheckState == UpdateCheckState.Failed, "check failed");
        Gui.Settle();

        Assert.Null(app.ViewModel.Banner);
        Assert.False(Find<Button>(app, "InstallUpdateButton").IsVisible);

        app.ShowSettingsPage("Updates");
        app.ViewModel.Settings.Open();
        Gui.Settle();
        Assert.Equal("Couldn’t check for updates", Find<TextBlock>(app, "UpdateStatusTitle").Text);
        Assert.Equal("Check your connection and try again.", Find<TextBlock>(app, "UpdateStatusNote").Text);
        Assert.Equal("Try again", Find<Button>(app, "UpdateActionButton").Content);

        shouldFail = false;
        Gui.Click(app.Window, Find<Button>(app, "UpdateActionButton"));
        await Gui.UntilAsync(() => app.ViewModel.Updates.CheckState == UpdateCheckState.UpToDate, "recovered");
        Gui.Settle();
        Assert.Equal("MusicSpin is up to date", Find<TextBlock>(app, "UpdateStatusTitle").Text);
    }

    [AvaloniaFact]
    [Trait("Category", "Unhappy")]
    public async Task Download_or_install_failure_shows_error_in_dialog_without_restarting()
    {
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
            PrepareHandler = (_, _, _) => Task.FromException<PreparedUpdate>(
                new UpdateException(UpdateFailureKind.IntegrityFailed, "The downloaded update failed SHA-256 verification and was discarded.")),
        };

        await using var app = await OpenAsync(updates);
        await Gui.UntilAsync(() => app.ViewModel.Updates.ShowSidebarInstallButton, "sidebar button");

        var restarted = false;
        app.ViewModel.RestartRequested += (_, _) => restarted = true;

        Gui.Click(app.Window, Find<Button>(app, "InstallUpdateButton"));
        Gui.Click(app.Window, Find<Button>(app, "ConfirmInstallUpdate"));
        await Gui.UntilAsync(() => app.ViewModel.Updates.Confirm.InstallState == UpdateInstallState.Failed, "install failed");
        Gui.Settle();

        Assert.True(app.ViewModel.Updates.Confirm.IsOpen);
        Assert.False(restarted);
        Assert.Equal(0, updates.InstallCalls);
        Assert.Equal("The downloaded update failed SHA-256 verification and was discarded.", Find<TextBlock>(app, "UpdateErrorText").Text);
        Assert.True(Find<Button>(app, "ConfirmInstallUpdate").IsEnabled); // user can retry
        Assert.True(Find<Button>(app, "CancelUpdate").IsEnabled);
    }

    [Fact]
    [Trait("Category", "Unhappy")]
    public void Deferred_update_error_appears_as_startup_warning()
    {
        var root = TempDir.Create("deferred-startup");
        try
        {
            var data = new DataDirectory(Path.Combine(root, "data"), DataDirectorySource.Override);
            Directory.CreateDirectory(data.Path);
            File.WriteAllText(Path.Combine(data.Path, UpdatePlatform.UpdateErrorFileName), "MusicSpin couldn't finish installing the update: access denied");

            var (_, warning) = AppHost.Start(data);

            Assert.NotNull(warning);
            Assert.Contains("couldn't finish installing the update", warning, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(data.Path, UpdatePlatform.UpdateErrorFileName)));
        }
        finally
        {
            TempDir.TryDelete(root);
        }
    }

    // ---- Visual snapshots (fixed versions, independent of Directory.Build.props) ---------------------------------

    [AvaloniaTheory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    public async Task Snapshot_of_sidebar_with_update_available(AppTheme theme)
    {
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };
        await using var app = await OpenAsync(updates, theme);
        await Gui.UntilAsync(() => app.ViewModel.Updates.ShowSidebarInstallButton, "sidebar update shown");
        Gui.FinishAnimations();

        Snapshots.Match(app.Window, Find<SidebarView>(app, "SidebarView"), $"sidebar-update-{theme.ToString().ToLowerInvariant()}");
    }

    [AvaloniaTheory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    public async Task Snapshot_of_Settings_Updates_available(AppTheme theme)
    {
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };
        await using var app = await OpenAsync(updates, theme);
        await Gui.UntilAsync(() => app.ViewModel.Updates.CheckState == UpdateCheckState.Available, "available");
        app.ShowSettingsPage("Updates");
        app.ViewModel.Settings.Open();
        Gui.FinishAnimations();

        Snapshots.Match(app.Window, Find<Border>(app, "Dialog"), $"settings-updates-available-{theme.ToString().ToLowerInvariant()}");
    }

    [AvaloniaTheory]
    [InlineData(AppTheme.Dark)]
    [InlineData(AppTheme.Light)]
    public async Task Snapshot_of_update_confirm_dialog(AppTheme theme)
    {
        var release = SampleRelease();
        var updates = new StubUpdateService(CurrentVer)
        {
            CheckHandler = _ => Task.FromResult(new UpdateCheckResult(true, CurrentVer, release, new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero))),
        };
        await using var app = await OpenAsync(updates, theme);
        await Gui.UntilAsync(() => app.ViewModel.Updates.ShowSidebarInstallButton, "available");
        app.ViewModel.Updates.OpenInstallConfirmationCommand.Execute(null);
        Gui.FinishAnimations();

        Snapshots.Match(app.Window, Find<Border>(app, "UpdateConfirmBox"), $"update-confirm-{theme.ToString().ToLowerInvariant()}");
    }

    // ---- test double ---------------------------------------------------------------------------------------------

    private sealed class StubUpdateService(AppVersion currentVersion) : IUpdateService
    {
        public AppVersion CurrentVersion { get; } = currentVersion;

        public int CheckCalls { get; private set; }

        public int PrepareCalls { get; private set; }

        public int InstallCalls { get; private set; }

        public List<Uri> OpenedUrls { get; } = [];

        public Func<CancellationToken, Task<UpdateCheckResult>>? CheckHandler { get; init; }

        public Func<UpdateRelease, IProgress<UpdateProgress>?, CancellationToken, Task<PreparedUpdate>>? PrepareHandler { get; init; }

        public Func<PreparedUpdate, CancellationToken, Task>? InstallHandler { get; init; }

        public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
        {
            CheckCalls++;
            return CheckHandler is { } handler
                ? handler(cancellationToken)
                : Task.FromResult(new UpdateCheckResult(false, CurrentVersion, null, DateTimeOffset.UtcNow));
        }

        public Task<PreparedUpdate> PrepareAsync(UpdateRelease release, IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            PrepareCalls++;
            return PrepareHandler is { } handler
                ? handler(release, progress, cancellationToken)
                : Task.FromException<PreparedUpdate>(new UpdateException(UpdateFailureKind.InstallFailed, "Not configured."));
        }

        public Task InstallAndRestartAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default)
        {
            InstallCalls++;
            return InstallHandler is { } handler ? handler(prepared, cancellationToken) : Task.CompletedTask;
        }

        public void OpenUrl(Uri uri) => OpenedUrls.Add(uri);
    }
}
