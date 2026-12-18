namespace NOVR.Installer.Services;

public readonly struct ReleaseVersion : IEquatable<ReleaseVersion>, IComparable<ReleaseVersion>
{
    public static ReleaseVersion Zero => new(0, 0, 0, 0, null, "0.0.0");

    public ReleaseVersion(string meta)
    {
        if (!TryParse(meta, out var parsed))
            throw new ArgumentException($"Malformed version string: '{meta}'.", nameof(meta));

        Major = parsed.Major;
        Minor = parsed.Minor;
        Patch = parsed.Patch;
        Revision = parsed.Revision;
        Prerelease = parsed.Prerelease;
        Version = parsed.Version;
    }

    private ReleaseVersion(int major, int minor, int patch, int revision, string? prerelease, string version)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Revision = revision;
        Prerelease = prerelease;
        Version = version;
    }

    public string Version { get; }
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public int Revision { get; }
    public string? Prerelease { get; }

    public static bool TryParse(string? meta, out ReleaseVersion result)
    {
        result = Zero;
        if (string.IsNullOrWhiteSpace(meta))
            return false;

        var firstLine = meta.Split('\n')[0].Trim();
        if (string.IsNullOrWhiteSpace(firstLine))
            return false;

        var normalized = firstLine;
        if (normalized.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[1..].Trim();

        // Strip build metadata (+...)
        var plusIndex = normalized.IndexOf('+');
        if (plusIndex >= 0)
            normalized = normalized[..plusIndex];

        string? prerelease = null;
        var dashIndex = normalized.IndexOf('-');
        if (dashIndex >= 0)
        {
            prerelease = normalized[(dashIndex + 1)..].Trim();
            if (string.IsNullOrEmpty(prerelease))
                prerelease = null;
            normalized = normalized[..dashIndex];
        }

        var parts = normalized.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
            return false;

        if (!int.TryParse(parts[0], out var major) || major < 0 ||
            !int.TryParse(parts[1], out var minor) || minor < 0)
        {
            return false;
        }

        var patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0))
            return false;

        var revision = 0;
        if (parts.Length == 4 && (!int.TryParse(parts[3], out revision) || revision < 0))
            return false;

        result = new ReleaseVersion(major, minor, patch, revision, prerelease, firstLine);
        return true;
    }

    public int CompareTo(ReleaseVersion other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0) return cmp;
        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0) return cmp;
        cmp = Revision.CompareTo(other.Revision);
        if (cmp != 0) return cmp;

        // Release version (no prerelease) is newer than a prerelease of the same numeric version.
        if (Prerelease is null && other.Prerelease is not null) return 1;
        if (Prerelease is not null && other.Prerelease is null) return -1;
        return string.Compare(Prerelease, other.Prerelease, StringComparison.OrdinalIgnoreCase);
    }

    public bool Equals(ReleaseVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is ReleaseVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Revision, Prerelease?.ToLowerInvariant());

    public static bool operator ==(ReleaseVersion lhs, ReleaseVersion rhs) => lhs.Equals(rhs);
    public static bool operator !=(ReleaseVersion lhs, ReleaseVersion rhs) => !lhs.Equals(rhs);
    public static bool operator >(ReleaseVersion lhs, ReleaseVersion rhs) => lhs.CompareTo(rhs) > 0;
    public static bool operator <(ReleaseVersion lhs, ReleaseVersion rhs) => lhs.CompareTo(rhs) < 0;
    public static bool operator >=(ReleaseVersion lhs, ReleaseVersion rhs) => lhs.CompareTo(rhs) >= 0;
    public static bool operator <=(ReleaseVersion lhs, ReleaseVersion rhs) => lhs.CompareTo(rhs) <= 0;

    public static explicit operator ReleaseVersion(string file) => new(file);

    public override string ToString() => Version ?? "0.0.0";
}
