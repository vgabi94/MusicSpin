using System.Runtime.InteropServices;

namespace MusicSpin.Core.Updates;

/// <summary>Platform runtime identifiers, release asset matching, checksum parsing and package layout validation.</summary>
public static class UpdatePlatform
{
    public const string RepositoryOwner = "vgabi94";
    public const string RepositoryName = "MusicSpin";
    public const string ChecksumsFileName = "SHA256SUMS.txt";
    public const string UpdateErrorFileName = "update-error.txt";

    public static readonly Uri ReleasesApiUri = new($"https://api.github.com/repos/{RepositoryOwner}/{RepositoryName}/releases?per_page=100");
    public static readonly Uri ReleasesPageUri = new($"https://github.com/{RepositoryOwner}/{RepositoryName}/releases");

    public static Uri ReleaseTagUri(string tagName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        return new Uri($"https://github.com/{RepositoryOwner}/{RepositoryName}/releases/tag/{Uri.EscapeDataString(tagName)}");
    }

    public static string CurrentRuntimeIdentifier()
    {
        var os = OperatingSystem.IsWindows() ? "win"
            : OperatingSystem.IsMacOS() ? "osx"
            : OperatingSystem.IsLinux() ? "linux"
            : throw new PlatformNotSupportedException("Unsupported operating system for self-update.");

        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Unsupported processor architecture '{other}' for self-update."),
        };

        return $"{os}-{arch}";
    }

    public static string ExpectedTarGzName(AppVersion version, string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);
        return $"musicspin-{version.DisplayVersion}-{runtimeIdentifier}.tar.gz";
    }

    public static string ExpectedZipName(AppVersion version, string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);
        return $"musicspin-{version.DisplayVersion}-{runtimeIdentifier}.zip";
    }

    public static UpdateAsset? FindPackageAsset(IReadOnlyList<UpdateAsset> assets, AppVersion version, string runtimeIdentifier)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var tarGz = ExpectedTarGzName(version, runtimeIdentifier);
        var exact = assets.FirstOrDefault(a => a.Name.Equals(tarGz, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        var zip = ExpectedZipName(version, runtimeIdentifier);
        return assets.FirstOrDefault(a => a.Name.Equals(zip, StringComparison.OrdinalIgnoreCase));
    }

    public static UpdateAsset? FindChecksumsAsset(IReadOnlyList<UpdateAsset> assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        return assets.FirstOrDefault(a => a.Name.Equals(ChecksumsFileName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Parses a <c>sha256sum</c> manifest (<c>&lt;64 hex&gt;  &lt;filename&gt;</c> or <c>&lt;64 hex&gt; *&lt;filename&gt;</c>)
    /// and returns the normalized lowercase 64-hex digest for <paramref name="assetName"/>, or null if absent/invalid.
    /// </summary>
    public static string? ParseSha256Sum(string manifestContent, string assetName)
    {
        if (string.IsNullOrWhiteSpace(manifestContent) || string.IsNullOrWhiteSpace(assetName))
        {
            return null;
        }

        foreach (var rawLine in manifestContent.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length < 66)
            {
                continue;
            }

            var separator = line.IndexOfAny([' ', '\t']);
            if (separator != 64)
            {
                continue;
            }

            var hash = line[..64];
            if (!IsHex64(hash))
            {
                continue;
            }

            var namePart = line[64..].TrimStart(' ', '\t');
            if (namePart.StartsWith('*'))
            {
                namePart = namePart[1..];
            }

            if (namePart.StartsWith("./", StringComparison.Ordinal))
            {
                namePart = namePart[2..];
            }

            if (namePart.Equals(assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hash.ToLowerInvariant();
            }
        }

        return null;
    }

    public static bool IsAllowedHttpsUri(Uri? uri)
        => uri is { IsAbsoluteUri: true } && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedReleaseHtmlUri(Uri? uri)
        => IsAllowedHttpsUri(uri)
           && uri!.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
           && uri.AbsolutePath.StartsWith($"/{RepositoryOwner}/{RepositoryName}/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Verifies that the extracted archive has the expected MusicSpin desktop and CLI binaries for <paramref name="runtimeIdentifier"/>.</summary>
    public static void ValidateExtractedPayload(string extractedDirectory, string runtimeIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extractedDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        string[] requiredFiles = runtimeIdentifier switch
        {
            var r when r.StartsWith("win-", StringComparison.OrdinalIgnoreCase) => ["MusicSpin.exe", "music-spin.exe"],
            var r when r.StartsWith("osx-", StringComparison.OrdinalIgnoreCase) => [Path.Combine("MusicSpin.app", "Contents", "MacOS", "MusicSpin"), "music-spin"],
            var r when r.StartsWith("linux-", StringComparison.OrdinalIgnoreCase) => ["MusicSpin", "music-spin"],
            _ => throw new UpdateException(UpdateFailureKind.InvalidPackage, $"Unsupported runtime identifier '{runtimeIdentifier}'."),
        };

        foreach (var relative in requiredFiles)
        {
            var full = Path.Combine(extractedDirectory, relative);
            if (!File.Exists(full))
            {
                throw new UpdateException(UpdateFailureKind.InvalidPackage,
                    $"The downloaded update package is incomplete (missing '{relative}').");
            }
        }
    }

    public static string ExecutablePathInInstallDirectory(string installDirectory, string runtimeIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        if (runtimeIdentifier.StartsWith("win-", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(installDirectory, "MusicSpin.exe");
        }

        if (runtimeIdentifier.StartsWith("osx-", StringComparison.OrdinalIgnoreCase))
        {
            return Path.Combine(installDirectory, "MusicSpin.app", "Contents", "MacOS", "MusicSpin");
        }

        return Path.Combine(installDirectory, "MusicSpin");
    }

    private static bool IsHex64(string value)
    {
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            var isHex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
