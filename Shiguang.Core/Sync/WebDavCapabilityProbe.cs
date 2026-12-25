namespace Shiguang.Core.Sync;

/// <summary>
/// ETag strength判定 shared by the accounting and vault sync
/// lines. The legacy conditional-write scratch probe that used
/// to live here served the old diary engine's tier decision;
/// V4 needs no conditional-write tier, so the probe retired
/// with the old engine (2026-12-25).
/// </summary>
public static class WebDavCapabilityProbe
{
    /// <summary>Strong ETag: quoted and not weak-prefixed.</summary>
    public static bool IsStrongETag(string? etag) =>
        etag is { Length: >= 3 }
        && etag[0] == '"'
        && etag[^1] == '"'
        && etag[1..^1].All(c => c is '!' or (>= '#' and <= '~') or (>= '\u0080' and <= '\u00ff'));
}
