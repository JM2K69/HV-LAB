using HVLab.Services;

namespace HVLab.Helpers;

/// <summary>Application metadata read from the assembly (single source: VersionPrefix in Directory.Build.props).</summary>
public static class AppInfo
{
    /// <summary>Display version, e.g. "v1.0.0" or "v1.1.0-beta.1" (informational version without the commit hash).</summary>
    public static string Version { get; } = "v" + UpdateService.CurrentVersion();
}
