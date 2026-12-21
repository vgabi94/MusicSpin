using System.Globalization;

namespace MusicSpin.Core.Updates;

/// <summary>
/// Semantic version parsed from a MusicSpin build version or GitHub release tag (e.g. <c>1.2.0</c>, <c>v1.2.0</c>,
/// <c>1.2.0+abc</c>, <c>1.2.0-beta.1</c>). Only stable versions (<see cref="IsStable"/>) are offered as updates.
/// </summary>
public sealed record AppVersion : IComparable<AppVersion>
{
    public AppVersion(int major, int minor, int patch, string? prerelease = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(major);
        ArgumentOutOfRangeException.ThrowIfNegative(minor);
        ArgumentOutOfRangeException.ThrowIfNegative(patch);
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = string.IsNullOrWhiteSpace(prerelease) ? null : prerelease.Trim();
    }

    public int Major { get; }

    public int Minor { get; }

    public int Patch { get; }

    public string? Prerelease { get; }

    public bool IsStable => Prerelease is null;

    public string DisplayVersion => Prerelease is null
        ? string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}")
        : string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}-{Prerelease}");

    public bool IsNewerStableThan(AppVersion current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return IsStable && CompareTo(current) > 0;
    }

    public int CompareTo(AppVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        if (Prerelease is null && other.Prerelease is null)
        {
            return 0;
        }

        if (Prerelease is null)
        {
            return 1;
        }

        if (other.Prerelease is null)
        {
            return -1;
        }

        return string.Compare(Prerelease, other.Prerelease, StringComparison.OrdinalIgnoreCase);
    }

    public static bool operator <(AppVersion? left, AppVersion? right)
        => left is null ? right is not null : left.CompareTo(right) < 0;

    public static bool operator <=(AppVersion? left, AppVersion? right)
        => left is null || left.CompareTo(right) <= 0;

    public static bool operator >(AppVersion? left, AppVersion? right)
        => left is not null && left.CompareTo(right) > 0;

    public static bool operator >=(AppVersion? left, AppVersion? right)
        => left is null ? right is null : left.CompareTo(right) >= 0;

    public override string ToString() => DisplayVersion;

    public static bool TryParse(string? text, out AppVersion? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var s = text.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        var plus = s.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            s = s[..plus];
        }

        string? prerelease = null;
        var dash = s.IndexOf('-', StringComparison.Ordinal);
        if (dash >= 0)
        {
            prerelease = s[(dash + 1)..];
            if (string.IsNullOrWhiteSpace(prerelease))
            {
                return false;
            }

            s = s[..dash];
        }

        var parts = s.Split('.');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }

        var patch = 0;
        if (parts.Length == 3 && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return false;
        }

        version = new AppVersion(major, minor, patch, prerelease);
        return true;
    }

    public static AppVersion Parse(string text)
        => TryParse(text, out var version) && version is not null
            ? version
            : throw new FormatException($"'{text}' is not a valid MusicSpin version.");
}
