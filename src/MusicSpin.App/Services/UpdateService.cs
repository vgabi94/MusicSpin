using System.Diagnostics;
using MusicSpin.App.ViewModels;
using MusicSpin.Core.Hosting;
using MusicSpin.Core.Updates;

namespace MusicSpin.App.Services;

/// <summary>Checks GitHub Releases, downloads and verifies packages, and launches the platform update installer.</summary>
public interface IUpdateService
{
    AppVersion CurrentVersion { get; }

    /// <summary>False only for <see cref="NullUpdateService"/> in non-update tests so they never write startup timestamps.</summary>
    bool SupportsStartupCheck => true;

    Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default);

    Task<PreparedUpdate> PrepareAsync(UpdateRelease release, IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default);

    Task InstallAndRestartAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default);

    void OpenUrl(Uri uri);
}

/// <summary>No-op update service used by tests that do not exercise updates.</summary>
public sealed class NullUpdateService : IUpdateService
{
    public static NullUpdateService Instance { get; } = new();

    private NullUpdateService()
    {
    }

    public AppVersion CurrentVersion { get; } = GitHubUpdateService.ResolveAppVersion();

    public bool SupportsStartupCheck => false;

    public Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new UpdateCheckResult(false, CurrentVersion, null, TimeProvider.System.GetUtcNow()));

    public Task<PreparedUpdate> PrepareAsync(UpdateRelease release, IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
        => Task.FromException<PreparedUpdate>(new UpdateException(UpdateFailureKind.InstallFailed, "Updates are disabled in this test environment."));

    public Task InstallAndRestartAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default)
        => Task.FromException(new UpdateException(UpdateFailureKind.InstallFailed, "Updates are disabled in this test environment."));

    public void OpenUrl(Uri uri)
    {
    }
}

/// <summary>Production update service backed by GitHub Releases for <c>vgabi94/MusicSpin</c>.</summary>
public sealed class GitHubUpdateService : IUpdateService, IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly GitHubReleaseChecker _checker;
    private readonly UpdatePackagePreparer _preparer;
    private readonly DataDirectory _dataDirectory;
    private readonly TimeProvider _time;
    private readonly AppLog _log;
    private readonly string _installDirectory;
    private readonly string? _explicitDataDirectory;
    private readonly string _runtimeIdentifier;

    public GitHubUpdateService(
        DataDirectory dataDirectory,
        TimeProvider time,
        AppLog log,
        string? explicitDataDirectory = null,
        AppVersion? currentVersion = null,
        string? installDirectory = null,
        string? runtimeIdentifier = null,
        HttpClient? httpClient = null,
        Uri? releasesEndpoint = null)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(log);
        _dataDirectory = dataDirectory;
        _time = time;
        _log = log;
        _explicitDataDirectory = explicitDataDirectory;
        _installDirectory = installDirectory ?? AppPaths.ExecutableDirectory;
        _runtimeIdentifier = runtimeIdentifier ?? UpdatePlatform.CurrentRuntimeIdentifier();
        CurrentVersion = currentVersion ?? ResolveAppVersion();

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            _ownsHttp = true;
        }

        _checker = new GitHubReleaseChecker(_http, time, releasesEndpoint);
        _preparer = new UpdatePackagePreparer(_http);
    }

    public AppVersion CurrentVersion { get; }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = new CancellationTokenSource(GitHubReleaseChecker.DefaultTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            return await _checker.CheckAsync(CurrentVersion, _runtimeIdentifier, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException(UpdateFailureKind.Network, "The update check timed out. Check your connection and try again.", ex);
        }
    }

    public Task<PreparedUpdate> PrepareAsync(UpdateRelease release, IProgress<UpdateProgress>? progress = null, CancellationToken cancellationToken = default)
        => _preparer.DownloadAndPrepareAsync(release, _runtimeIdentifier, _installDirectory, progress, cancellationToken: cancellationToken);

    public Task InstallAndRestartAsync(PreparedUpdate prepared, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        cancellationToken.ThrowIfCancellationRequested();

        if (OperatingSystem.IsWindows())
        {
            var backupDir = Path.Combine(prepared.StagingDirectory, "backup");
            var relaunchExe = UpdatePlatform.ExecutablePathInInstallDirectory(prepared.InstallDirectory, _runtimeIdentifier);
            var errorFile = Path.Combine(_dataDirectory.Path, UpdatePlatform.UpdateErrorFileName);
            var script = StagedUpdateApplier.WriteWindowsApplyScript(
                prepared.StagingDirectory,
                prepared.ExtractedDirectory,
                prepared.InstallDirectory,
                backupDir,
                Environment.ProcessId,
                relaunchExe,
                _explicitDataDirectory,
                errorFile);
            prepared.MarkHandedOff();
            StagedUpdateApplier.LaunchWindowsApplyHelper(script);
            return Task.CompletedTask;
        }

        return Task.Run(() =>
        {
            var backupDir = Path.Combine(prepared.StagingDirectory, "backup");
            StagedUpdateApplier.ApplyInPlace(prepared.ExtractedDirectory, prepared.InstallDirectory, backupDir);
            StagedUpdateApplier.LaunchUpdatedApplication(prepared.InstallDirectory, _runtimeIdentifier, _explicitDataDirectory);
        }, cancellationToken);
    }

    public void OpenUrl(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!UpdatePlatform.IsAllowedHttpsUri(uri))
        {
            return;
        }

        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                psi = new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true };
            }
            else if (OperatingSystem.IsMacOS())
            {
                psi = new ProcessStartInfo("open", uri.AbsoluteUri) { UseShellExecute = false };
            }
            else
            {
                psi = new ProcessStartInfo("xdg-open", uri.AbsoluteUri) { UseShellExecute = false };
            }

            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            _log.Write($"open url '{uri}' failed", ex);
        }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }

    internal static AppVersion ResolveAppVersion()
    {
        var raw = AboutViewModel.VersionOf(typeof(GitHubUpdateService).Assembly);
        return AppVersion.TryParse(raw, out var parsed) && parsed is not null ? parsed : new AppVersion(0, 0, 0);
    }
}
