namespace HVLab.Models;

/// <summary>
/// A release of HV-LAB Manager published on GitHub: its version ("2.4.0"), its page, and the zip the release workflow
/// attaches (HV-LAB-&lt;version&gt;-win-x64.zip) with its SHA-256: the digest GitHub computes for the asset, or the
/// .sha256 file published next to it.
/// </summary>
public sealed record UpdateInfo(string Version, string PageUrl, string ZipUrl, long ZipSize, string? Sha256, string? Sha256Url);
