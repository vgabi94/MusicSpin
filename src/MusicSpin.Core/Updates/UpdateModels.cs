namespace MusicSpin.Core.Updates;

public enum UpdateFailureKind
{
    Network,
    RateLimited,
    InvalidResponse,
    MissingAsset,
    IntegrityFailed,
    ExtractionFailed,
    InvalidPackage,
    InstallNotWritable,
    InstallFailed,
}

public sealed class UpdateException(UpdateFailureKind kind, string message, Exception? innerException = null)
    : MusicSpinException(MusicSpinErrorCode.Unknown, message, innerException)
{
    public UpdateFailureKind Kind { get; } = kind;
}

public sealed record UpdateAsset(string Name, Uri DownloadUrl, long Size);

public sealed record UpdateRelease(
    AppVersion Version,
    string TagName,
    Uri HtmlUrl,
    UpdateAsset? PackageAsset,
    UpdateAsset? ChecksumsAsset,
    DateTimeOffset? PublishedAt);

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    AppVersion CurrentVersion,
    UpdateRelease? Release,
    DateTimeOffset CheckedAtUtc);

public enum UpdateStage
{
    Downloading,
    Verifying,
    Extracting,
    Installing,
}

public sealed record UpdateProgress(UpdateStage Stage, double? Fraction, long BytesDownloaded = 0, long? TotalBytes = null);

/// <summary>A downloaded, checksum-verified, extracted and validated update ready to replace the current installation.</summary>
public sealed class PreparedUpdate(
    UpdateRelease release,
    string stagingDirectory,
    string extractedDirectory,
    string installDirectory) : IDisposable
{
    private bool _handedOff;
    private bool _disposed;

    public UpdateRelease Release { get; } = release ?? throw new ArgumentNullException(nameof(release));

    public string StagingDirectory { get; } = stagingDirectory ?? throw new ArgumentNullException(nameof(stagingDirectory));

    public string ExtractedDirectory { get; } = extractedDirectory ?? throw new ArgumentNullException(nameof(extractedDirectory));

    public string InstallDirectory { get; } = installDirectory ?? throw new ArgumentNullException(nameof(installDirectory));

    /// <summary>Marks the staging directory as owned by an external helper process so <see cref="Dispose"/> leaves it intact.</summary>
    public void MarkHandedOff() => _handedOff = true;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_handedOff)
        {
            return;
        }

        try
        {
            if (Directory.Exists(StagingDirectory))
            {
                Directory.Delete(StagingDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best-effort temp cleanup
        }
    }
}
