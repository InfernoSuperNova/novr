namespace NOVR.Installer.Services;

// Published tags use x.y.z, x.y.z-rc.N or x.y.z-dev.N.
public readonly record struct ReleaseVersion : IComparable<ReleaseVersion>
{
    public string Version { get; }
    private readonly System.Version _core;
    private readonly int _stage;
    private readonly int _number;
    public bool IsPreview => _stage < 2;

    public ReleaseVersion(string meta)
    {
        Version = meta.Split('\n')[0].Trim();
        var parts = Version.TrimStart('v').Split('-', 2);
        if (!System.Version.TryParse(parts[0], out var core) || core.Build < 0 || core.Revision >= 0)
            throw new ArgumentException("Invalid NOVR version.", nameof(meta));
        _core = core;
        _stage = 2;
        if (parts.Length == 1) return;
        var suffix = parts[1].Split('.');
        if (suffix.Length != 2 || suffix[0] is not ("rc" or "dev") ||
            !int.TryParse(suffix[1], out _number) || _number < 0)
            throw new ArgumentException("Invalid NOVR preview version.", nameof(meta));
        _stage = suffix[0] == "rc" ? 1 : 0;
    }

    public int CompareTo(ReleaseVersion other) =>
        (_core, _stage, _number).CompareTo((other._core, other._stage, other._number));

    public static explicit operator ReleaseVersion(string file) => new(file);
    public override string ToString() => Version;
}
