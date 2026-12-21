using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicSpin.App.Services;
using MusicSpin.Core;
using MusicSpin.Core.Updates;

namespace MusicSpin.App.ViewModels;

public enum UpdateCheckState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Failed,
}

public enum UpdateInstallState
{
    Idle,
    Downloading,
    Verifying,
    Extracting,
    Installing,
    Failed,
}

/// <summary>
/// Confirmation dialog for downloading, verifying, installing an update and restarting MusicSpin.
/// Registered as a layer above Settings so it can open from either the sidebar button or Settings › Updates.
/// </summary>
public sealed partial class UpdateConfirmViewModel : LayerViewModel, IDisposable
{
    private readonly IUpdateService _updates;
    private readonly IUiDispatcher _ui;
    private readonly AppLog _log;
    private readonly Func<Task> _stopBeforeRestart;
    private readonly Action _requestExit;
    private CancellationTokenSource? _installCts;

    public UpdateConfirmViewModel(
        IUpdateService updates,
        IUiDispatcher ui,
        AppLog log,
        Func<Task> stopBeforeRestart,
        Action requestExit)
    {
        ArgumentNullException.ThrowIfNull(updates);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(stopBeforeRestart);
        ArgumentNullException.ThrowIfNull(requestExit);
        _updates = updates;
        _ui = ui;
        _log = log;
        _stopBeforeRestart = stopBeforeRestart;
        _requestExit = requestExit;
    }

    public override int Order => LayerOrder.UpdateConfirm;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(Message), nameof(ReleaseUri))]
    [NotifyCanExecuteChangedFor(nameof(InstallAndRestartCommand))]
    public partial UpdateRelease? Release { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(CanClose), nameof(ProgressText), nameof(IsIndeterminate), nameof(HasError))]
    [NotifyCanExecuteChangedFor(nameof(InstallAndRestartCommand))]
    public partial UpdateInstallState InstallState { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProgressText), nameof(IsIndeterminate))]
    public partial double? ProgressFraction { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorMessage { get; private set; }

    public string Title => Release is { } release
        ? $"Install MusicSpin {release.Version.DisplayVersion}?"
        : "Install update?";

    public string Message =>
        $"You’re using version {_updates.CurrentVersion.DisplayVersion}. MusicSpin will download the update from GitHub, stop playback and restart to finish installing.";

    public Uri? ReleaseUri => Release?.HtmlUrl;

    public bool IsBusy => InstallState is UpdateInstallState.Downloading
        or UpdateInstallState.Verifying
        or UpdateInstallState.Extracting
        or UpdateInstallState.Installing;

    public bool CanClose => InstallState != UpdateInstallState.Installing;

    public bool IsIndeterminate => IsBusy && ProgressFraction is null;

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public string? ProgressText => InstallState switch
    {
        UpdateInstallState.Downloading when ProgressFraction is { } fraction && Release is { } release =>
            string.Create(CultureInfo.InvariantCulture, $"Downloading MusicSpin {release.Version.DisplayVersion}… {Math.Round(fraction * 100):0}%"),
        UpdateInstallState.Downloading when Release is { } release =>
            $"Downloading MusicSpin {release.Version.DisplayVersion}…",
        UpdateInstallState.Verifying => "Verifying download…",
        UpdateInstallState.Extracting => "Preparing update…",
        UpdateInstallState.Installing => "Stopping playback and restarting…",
        _ => null,
    };

    public void Show(UpdateRelease release)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (IsBusy)
        {
            Open();
            return;
        }

        Release = release;
        InstallState = UpdateInstallState.Idle;
        ProgressFraction = null;
        ErrorMessage = null;
        Open();
    }

    public override void Close()
    {
        if (!CanClose)
        {
            return;
        }

        CancelDownload();
        base.Close();
    }

    protected override void OnOpenChanged(bool isOpen)
    {
        if (!isOpen && !IsBusy)
        {
            ErrorMessage = null;
            ProgressFraction = null;
            InstallState = UpdateInstallState.Idle;
        }
    }

    [RelayCommand]
    private void OpenRelease()
    {
        if (ReleaseUri is { } uri)
        {
            _updates.OpenUrl(uri);
        }
    }

    [RelayCommand(CanExecute = nameof(CanInstallAndRestart))]
    private async Task InstallAndRestartAsync()
    {
        if (Release is not { } release)
        {
            return;
        }

        _installCts?.Cancel();
        _installCts?.Dispose();
        var cts = _installCts = new CancellationTokenSource();

        ErrorMessage = null;
        ProgressFraction = 0;
        InstallState = UpdateInstallState.Downloading;

        PreparedUpdate? prepared = null;
        try
        {
            var progress = new Progress<UpdateProgress>(update => _ui.Post(() => ApplyProgress(update)));
            prepared = await _updates.PrepareAsync(release, progress, cts.Token).ConfigureAwait(true);
            cts.Token.ThrowIfCancellationRequested();

            InstallState = UpdateInstallState.Installing;
            ProgressFraction = null;

            await _stopBeforeRestart().ConfigureAwait(true);
            await _updates.InstallAndRestartAsync(prepared, CancellationToken.None).ConfigureAwait(true);
            prepared.Dispose();
            prepared = null;
            _requestExit();
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            prepared?.Dispose();
            if (ReferenceEquals(_installCts, cts))
            {
                InstallState = UpdateInstallState.Idle;
                ProgressFraction = null;
            }
        }
        catch (UpdateException ex)
        {
            prepared?.Dispose();
            _log.Write("update installation failed", ex);
            ErrorMessage = ex.Message;
            ProgressFraction = null;
            InstallState = UpdateInstallState.Failed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            prepared?.Dispose();
            _log.Write("update installation failed unexpectedly", ex);
            ErrorMessage = $"Could not install the update: {ex.Message}";
            ProgressFraction = null;
            InstallState = UpdateInstallState.Failed;
        }
        finally
        {
            if (ReferenceEquals(_installCts, cts))
            {
                _installCts = null;
            }

            cts.Dispose();
        }
    }

    private bool CanInstallAndRestart() => Release is not null && !IsBusy;

    private void ApplyProgress(UpdateProgress update)
    {
        if (!IsBusy)
        {
            return;
        }

        InstallState = update.Stage switch
        {
            UpdateStage.Downloading => UpdateInstallState.Downloading,
            UpdateStage.Verifying => UpdateInstallState.Verifying,
            UpdateStage.Extracting => UpdateInstallState.Extracting,
            UpdateStage.Installing => UpdateInstallState.Installing,
            _ => InstallState,
        };
        ProgressFraction = update.Stage == UpdateStage.Downloading ? update.Fraction : null;
    }

    private void CancelDownload()
    {
        if (_installCts is { } cts)
        {
            cts.Cancel();
        }
    }

    public void Dispose()
    {
        _installCts?.Cancel();
        _installCts?.Dispose();
        _installCts = null;
    }
}

/// <summary>
/// Manages startup and manual update checks, the persistent "Check for updates at startup" setting, the sidebar
/// "Install update" entry and the confirmation dialog.
/// </summary>
public sealed partial class UpdatesViewModel : ObservableObject, IDisposable
{
    public const string StartupEnabledNote = "Check GitHub Releases when MusicSpin opens.";
    public const string StartupDisabledNote = "When off, updates appear only here in Settings.";
    public const string SidebarInstructionNote = "Select Install update above Settings in the sidebar.";
    public const string DefaultCheckErrorNote = "Check your connection and try again.";

    private readonly IUpdateService _service;
    private readonly ISettingsService _settings;
    private readonly Notices _notices;
    private readonly TimeProvider _time;
    private readonly AppLog _log;
    private readonly bool _ready;
    private readonly CancellationTokenSource _life = new();
    private Task? _inFlightCheck;

    public UpdatesViewModel(
        IUpdateService service,
        ISettingsService settings,
        Notices notices,
        TimeProvider time,
        IUiDispatcher ui,
        AppLog log,
        Func<Task> stopBeforeRestart,
        Action requestExit)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(notices);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(log);
        _service = service;
        _settings = settings;
        _notices = notices;
        _time = time;
        _log = log;
        Confirm = new UpdateConfirmViewModel(service, ui, log, stopBeforeRestart, requestExit);

        CheckAtStartup = settings.Current.CheckForUpdatesAtStartup;
        LastCheckedUtc = settings.Current.LastUpdateCheckUtc;
        _ready = true;
    }

    public UpdateConfirmViewModel Confirm { get; }

    public string CurrentVersionText => _service.CurrentVersion.DisplayVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowSidebarInstallButton),
        nameof(StatusNote),
        nameof(ActionLabel),
        nameof(StartupCheckNote))]
    public partial bool CheckAtStartup { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(IsChecking),
        nameof(StatusTitle),
        nameof(StatusNote),
        nameof(ActionLabel),
        nameof(ShowSidebarInstallButton))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(PrimaryActionCommand))]
    public partial UpdateCheckState CheckState { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowSidebarInstallButton),
        nameof(AvailableVersionText),
        nameof(StatusTitle),
        nameof(StatusNote),
        nameof(ActionLabel))]
    [NotifyCanExecuteChangedFor(nameof(OpenInstallConfirmationCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenReleaseNotesCommand))]
    public partial UpdateRelease? AvailableUpdate { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusNote))]
    public partial DateTimeOffset? LastCheckedUtc { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusNote))]
    public partial string? CheckError { get; private set; }

    public bool IsChecking => CheckState == UpdateCheckState.Checking;

    /// <summary>Shown in the sidebar above Settings only when startup checks are enabled and an update is available.</summary>
    public bool ShowSidebarInstallButton => CheckAtStartup && AvailableUpdate is not null;

    public string AvailableVersionText => AvailableUpdate?.Version.DisplayVersion ?? string.Empty;

    public string StartupCheckNote => CheckAtStartup ? StartupEnabledNote : StartupDisabledNote;

    public string StatusTitle => CheckState switch
    {
        UpdateCheckState.Checking => "Checking for updates…",
        UpdateCheckState.Available when AvailableUpdate is { } release => $"MusicSpin {release.Version.DisplayVersion} is available",
        UpdateCheckState.UpToDate => "MusicSpin is up to date",
        UpdateCheckState.Failed => "Couldn’t check for updates",
        _ => $"MusicSpin {CurrentVersionText}",
    };

    public string StatusNote => CheckState switch
    {
        UpdateCheckState.Checking => "Checking GitHub Releases…",
        UpdateCheckState.Available when CheckAtStartup => SidebarInstructionNote,
        UpdateCheckState.Available => $"Installed version {CurrentVersionText}",
        UpdateCheckState.UpToDate when LastCheckedUtc is { } checkedAt =>
            $"Version {CurrentVersionText} · Checked {FormatRelativeTime(checkedAt, _time)}",
        UpdateCheckState.UpToDate => $"Version {CurrentVersionText}",
        UpdateCheckState.Failed => CheckError ?? DefaultCheckErrorNote,
        _ when LastCheckedUtc is { } checkedAt => $"Last checked {FormatRelativeTime(checkedAt, _time)}",
        _ => "Not checked yet",
    };

    public string ActionLabel => CheckState switch
    {
        UpdateCheckState.Checking => "Checking…",
        UpdateCheckState.Available when CheckAtStartup => "Release notes",
        UpdateCheckState.Available => "Install update",
        UpdateCheckState.Failed => "Try again",
        _ => "Check now",
    };

    /// <summary>Triggers a non-blocking startup check when <see cref="CheckAtStartup"/> is enabled.</summary>
    public void StartStartupCheck()
    {
        if (!CheckAtStartup || !_service.SupportsStartupCheck)
        {
            return;
        }

        _ = CheckCoreAsync(isStartup: true);
    }

    /// <summary>Refreshes relative timestamps when Settings › Updates is opened.</summary>
    public void RefreshDisplay() => OnPropertyChanged(nameof(StatusNote));

    [RelayCommand(CanExecute = nameof(CanCheck))]
    public Task CheckNowAsync() => CheckCoreAsync(isStartup: false);

    [RelayCommand(CanExecute = nameof(CanRunPrimaryAction))]
    private Task PrimaryActionAsync()
    {
        if (CheckState == UpdateCheckState.Available && AvailableUpdate is not null)
        {
            if (CheckAtStartup)
            {
                OpenReleaseNotes();
            }
            else
            {
                OpenInstallConfirmation();
            }

            return Task.CompletedTask;
        }

        return CheckCoreAsync(isStartup: false);
    }

    [RelayCommand(CanExecute = nameof(HasAvailableUpdate))]
    private void OpenInstallConfirmation()
    {
        if (AvailableUpdate is { } release)
        {
            Confirm.Show(release);
        }
    }

    [RelayCommand(CanExecute = nameof(HasAvailableUpdate))]
    private void OpenReleaseNotes()
    {
        if (AvailableUpdate is { } release)
        {
            _service.OpenUrl(release.HtmlUrl);
        }
    }

    private bool CanCheck() => CheckState != UpdateCheckState.Checking;

    private bool CanRunPrimaryAction() => CheckState != UpdateCheckState.Checking;

    private bool HasAvailableUpdate() => AvailableUpdate is not null;

    private Task CheckCoreAsync(bool isStartup)
    {
        if (_inFlightCheck is { IsCompleted: false } existing)
        {
            return existing;
        }

        var task = RunCheckAsync(isStartup);
        _inFlightCheck = task;
        return task;
    }

    private async Task RunCheckAsync(bool isStartup)
    {
        var previousAvailable = AvailableUpdate;
        CheckError = null;
        CheckState = UpdateCheckState.Checking;
        try
        {
            var result = await _service.CheckAsync(_life.Token).ConfigureAwait(true);
            LastCheckedUtc = result.CheckedAtUtc;
            PersistLastCheck(result.CheckedAtUtc);

            if (result.IsUpdateAvailable && result.Release is { } release)
            {
                AvailableUpdate = release;
                CheckState = UpdateCheckState.Available;
            }
            else
            {
                AvailableUpdate = null;
                CheckState = UpdateCheckState.UpToDate;
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
            AvailableUpdate = previousAvailable;
            CheckState = previousAvailable is not null ? UpdateCheckState.Available : UpdateCheckState.Idle;
        }
        catch (UpdateException ex)
        {
            _log.Write(isStartup ? "startup update check failed" : "update check failed", ex);
            AvailableUpdate = null;
            CheckError = ex.Message;
            CheckState = UpdateCheckState.Failed;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _log.Write(isStartup ? "startup update check failed" : "update check failed", ex);
            AvailableUpdate = null;
            CheckError = DefaultCheckErrorNote;
            CheckState = UpdateCheckState.Failed;
        }
        finally
        {
            _inFlightCheck = null;
        }
    }

    partial void OnCheckAtStartupChanged(bool value)
    {
        if (!_ready)
        {
            return;
        }

        try
        {
            _settings.Update(s => s with { CheckForUpdatesAtStartup = value });
        }
        catch (MusicSpinException ex)
        {
            _notices.Post($"The setting applies now but wasn't saved: {ex.Message}");
        }
    }

    private void PersistLastCheck(DateTimeOffset checkedAtUtc)
    {
        try
        {
            _settings.Update(s => s with { LastUpdateCheckUtc = checkedAtUtc });
        }
        catch (MusicSpinException ex)
        {
            _log.Write("could not save last update check timestamp", ex);
        }
    }

    public static string FormatRelativeTime(DateTimeOffset checkedAtUtc, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        var nowUtc = time.GetUtcNow();
        var elapsed = nowUtc - checkedAtUtc;
        if (elapsed < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }

        var localNow = TimeZoneInfo.ConvertTime(nowUtc, time.LocalTimeZone);
        var localChecked = TimeZoneInfo.ConvertTime(checkedAtUtc, time.LocalTimeZone);
        var dayDiff = (localNow.Date - localChecked.Date).Days;

        if (elapsed < TimeSpan.FromHours(1))
        {
            var minutes = (int)elapsed.TotalMinutes;
            return string.Create(CultureInfo.InvariantCulture, $"{minutes} {(minutes == 1 ? "minute" : "minutes")} ago");
        }

        if (dayDiff == 0)
        {
            var hours = (int)elapsed.TotalHours;
            return string.Create(CultureInfo.InvariantCulture, $"{hours} {(hours == 1 ? "hour" : "hours")} ago");
        }

        if (dayDiff == 1)
        {
            return "yesterday";
        }

        if (dayDiff is > 1 and < 7)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{dayDiff} days ago");
        }

        return localChecked.ToString("d MMM yyyy", CultureInfo.InvariantCulture);
    }

    public void Dispose()
    {
        _life.Cancel();
        _life.Dispose();
        Confirm.Dispose();
    }
}
