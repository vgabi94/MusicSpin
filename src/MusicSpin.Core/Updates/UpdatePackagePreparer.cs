using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using MusicSpin.Core.Hosting;

namespace MusicSpin.Core.Updates;

/// <summary>
/// Downloads a GitHub Release archive and its <c>SHA256SUMS.txt</c>, verifies SHA-256 integrity, safely extracts the
/// archive with path-traversal protection and validates the MusicSpin payload before installation.
/// </summary>
public sealed class UpdatePackagePreparer(HttpClient http)
{
    private const int MaxChecksumsBytes = 256 * 1024;
    private const int BufferSize = 81920;

    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));

    public async Task<PreparedUpdate> DownloadAndPrepareAsync(
        UpdateRelease release,
        string runtimeIdentifier,
        string installDirectory,
        IProgress<UpdateProgress>? progress = null,
        string? stagingRoot = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);

        StagedUpdateApplier.EnsureInstallDirectoryWritable(installDirectory);

        if (release.PackageAsset is not { } packageAsset)
        {
            throw new UpdateException(UpdateFailureKind.MissingAsset,
                $"No release package was found for {runtimeIdentifier}. Download it from GitHub instead.");
        }

        if (release.ChecksumsAsset is not { } checksumsAsset)
        {
            throw new UpdateException(UpdateFailureKind.IntegrityFailed,
                "The release is missing SHA256SUMS.txt, so the download cannot be verified.");
        }

        var root = stagingRoot ?? Path.GetTempPath();
        var stagingDir = Path.Combine(root, $"musicspin-update-{release.Version.DisplayVersion}-{Guid.NewGuid():N}");
        var extractedDir = Path.Combine(stagingDir, "extracted");
        Directory.CreateDirectory(extractedDir);

        var prepared = new PreparedUpdate(release, stagingDir, extractedDir, Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory)));
        try
        {
            progress?.Report(new UpdateProgress(UpdateStage.Downloading, 0));
            var checksumsText = await DownloadChecksumsAsync(checksumsAsset.DownloadUrl, release.Version, cancellationToken).ConfigureAwait(false);
            var expectedHash = UpdatePlatform.ParseSha256Sum(checksumsText, packageAsset.Name)
                ?? throw new UpdateException(UpdateFailureKind.IntegrityFailed,
                    $"SHA256SUMS.txt does not list a valid SHA-256 checksum for '{packageAsset.Name}'.");

            var archivePath = Path.Combine(stagingDir, packageAsset.Name);
            var actualHash = await DownloadAndHashAsync(packageAsset, archivePath, release.Version, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(new UpdateProgress(UpdateStage.Verifying, null));
            if (!HashesEqual(expectedHash, actualHash))
            {
                throw new UpdateException(UpdateFailureKind.IntegrityFailed,
                    "The downloaded update failed SHA-256 verification and was discarded.");
            }

            progress?.Report(new UpdateProgress(UpdateStage.Extracting, null));
            await Task.Run(() => ExtractArchive(archivePath, extractedDir), cancellationToken).ConfigureAwait(false);
            UpdatePlatform.ValidateExtractedPayload(extractedDir, runtimeIdentifier);

            return prepared;
        }
        catch
        {
            prepared.Dispose();
            throw;
        }
    }

    private async Task<string> DownloadChecksumsAsync(Uri url, AppVersion version, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(url, version);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new UpdateException(UpdateFailureKind.Network, "Could not download SHA256SUMS.txt from GitHub.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException(UpdateFailureKind.Network,
                    $"Could not download SHA256SUMS.txt (HTTP {(int)response.StatusCode}).");
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buffer = new byte[4096];
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    if (ms.Length + read > MaxChecksumsBytes)
                    {
                        throw new UpdateException(UpdateFailureKind.IntegrityFailed, "SHA256SUMS.txt is unexpectedly large.");
                    }

                    ms.Write(buffer, 0, read);
                }

                return Encoding.UTF8.GetString(ms.ToArray());
            }
            catch (UpdateException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                throw new UpdateException(UpdateFailureKind.Network, "Failed while reading SHA256SUMS.txt.", ex);
            }
        }
    }

    private async Task<string> DownloadAndHashAsync(
        UpdateAsset asset,
        string destinationPath,
        AppVersion version,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(asset.DownloadUrl, version);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new UpdateException(UpdateFailureKind.Network, "Could not download the update from GitHub.", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException(UpdateFailureKind.Network,
                    $"Download failed (HTTP {(int)response.StatusCode}).");
            }

            var totalBytes = response.Content.Headers.ContentLength ?? (asset.Size > 0 ? asset.Size : null);
            long downloaded = 0;

            try
            {
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var target = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
                var buffer = new byte[BufferSize];
                var lastReported = -1.0;

                while (true)
                {
                    var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    hasher.AppendData(buffer, 0, read);
                    downloaded += read;

                    if (progress is not null)
                    {
                        double? fraction = totalBytes is > 0 ? Math.Clamp((double)downloaded / totalBytes.Value, 0, 1) : null;
                        if (fraction is null || fraction.Value - lastReported >= 0.01 || downloaded == totalBytes)
                        {
                            lastReported = fraction ?? lastReported;
                            progress.Report(new UpdateProgress(UpdateStage.Downloading, fraction, downloaded, totalBytes));
                        }
                    }
                }

                await target.FlushAsync(cancellationToken).ConfigureAwait(false);
                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException)
            {
                throw new UpdateException(UpdateFailureKind.Network, "The update download was interrupted. Try again.", ex);
            }
        }
    }

    internal static void ExtractArchive(string archivePath, string destinationDirectory)
    {
        var fullRoot = EnsureTrailingSeparator(Path.GetFullPath(destinationDirectory));
        try
        {
            if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
                || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            {
                ExtractTarGz(archivePath, fullRoot);
            }
            else if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ExtractZip(archivePath, fullRoot);
            }
            else
            {
                throw new UpdateException(UpdateFailureKind.ExtractionFailed,
                    $"Unsupported update archive format '{Path.GetFileName(archivePath)}'.");
            }
        }
        catch (UpdateException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw new UpdateException(UpdateFailureKind.ExtractionFailed,
                "Could not extract the downloaded update package.", ex);
        }
    }

    private static void ExtractTarGz(string archivePath, string fullRoot)
    {
        using var file = File.OpenRead(archivePath);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new TarReader(gzip);

        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
            {
                continue;
            }

            var targetPath = ResolveSafePath(fullRoot, entry.Name, out var skipsUserData);
            if (skipsUserData)
            {
                continue;
            }

            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                    Directory.CreateDirectory(targetPath);
                    break;
                case TarEntryType.RegularFile:
                case TarEntryType.V7RegularFile:
                    var parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    entry.ExtractToFile(targetPath, overwrite: true);
                    if (!OperatingSystem.IsWindows() && entry.Mode != UnixFileMode.None)
                    {
                        File.SetUnixFileMode(targetPath, entry.Mode);
                    }

                    break;
                case TarEntryType.SymbolicLink:
                    if (string.IsNullOrWhiteSpace(entry.LinkName) || Path.IsPathRooted(entry.LinkName))
                    {
                        throw new UpdateException(UpdateFailureKind.ExtractionFailed, "Update archive contains an unsafe symbolic link.");
                    }

                    var linkParent = Path.GetDirectoryName(targetPath) ?? fullRoot;
                    var resolvedLink = Path.GetFullPath(Path.Combine(linkParent, entry.LinkName));
                    if (!IsWithinRoot(resolvedLink, fullRoot))
                    {
                        throw new UpdateException(UpdateFailureKind.ExtractionFailed, "Update archive contains a symbolic link escaping the package.");
                    }

                    Directory.CreateDirectory(linkParent);
                    if (File.Exists(targetPath))
                    {
                        File.Delete(targetPath);
                    }

                    File.CreateSymbolicLink(targetPath, entry.LinkName);
                    break;
                default:
                    throw new UpdateException(UpdateFailureKind.ExtractionFailed,
                        $"Update archive contains an unsupported entry type ({entry.EntryType}).");
            }
        }
    }

    private static void ExtractZip(string archivePath, string fullRoot)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries)
        {
            var isDirectory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
            var targetPath = ResolveSafePath(fullRoot, entry.FullName, out var skipsUserData);
            if (skipsUserData)
            {
                continue;
            }

            if (isDirectory)
            {
                Directory.CreateDirectory(targetPath);
                continue;
            }

            var parent = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            entry.ExtractToFile(targetPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
            {
                var unixMode = (UnixFileMode)((entry.ExternalAttributes >> 16) & 0xFFF);
                if (unixMode != UnixFileMode.None)
                {
                    File.SetUnixFileMode(targetPath, unixMode);
                }
            }
        }
    }

    private static string ResolveSafePath(string fullRoot, string entryName, out bool skipsUserData)
    {
        skipsUserData = false;
        var normalized = entryName.Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized is "" or ".")
        {
            skipsUserData = true;
            return fullRoot;
        }

        if (normalized.StartsWith('/') || Path.IsPathRooted(normalized))
        {
            throw new UpdateException(UpdateFailureKind.ExtractionFailed, $"Update archive contains an absolute path '{entryName}'.");
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            skipsUserData = true;
            return fullRoot;
        }

        if (segments.Any(s => s == ".."))
        {
            throw new UpdateException(UpdateFailureKind.ExtractionFailed, $"Update archive contains an unsafe path '{entryName}'.");
        }

        if (segments[0].Equals(AppPaths.PortableDataFolderName, StringComparison.OrdinalIgnoreCase))
        {
            skipsUserData = true;
            return fullRoot;
        }

        var combined = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
        if (!IsWithinRoot(combined, fullRoot))
        {
            throw new UpdateException(UpdateFailureKind.ExtractionFailed, $"Update archive path '{entryName}' escapes the extraction folder.");
        }

        return combined;
    }

    private static bool IsWithinRoot(string candidateFullPath, string fullRootWithSeparator)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return candidateFullPath.StartsWith(fullRootWithSeparator, comparison);
    }

    private static string EnsureTrailingSeparator(string path)
        => path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static bool HashesEqual(string expectedHex, string actualHex)
    {
        var expected = Encoding.ASCII.GetBytes(expectedHex.ToLowerInvariant());
        var actual = Encoding.ASCII.GetBytes(actualHex.ToLowerInvariant());
        return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    private static HttpRequestMessage CreateRequest(Uri url, AppVersion version)
    {
        if (!UpdatePlatform.IsAllowedHttpsUri(url))
        {
            throw new UpdateException(UpdateFailureKind.InvalidResponse, "Update download URL must use HTTPS.");
        }

        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("MusicSpin", version.DisplayVersion));
        return request;
    }
}
