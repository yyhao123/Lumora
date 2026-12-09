namespace Shiguang.Core.Services;

/// <summary>
/// FNV-1a 64-bit hash (Markdown live-render design §9 ruling 2),
/// computed over UTF-16 code units — low byte then high byte of each
/// unit — so the JS mirror in the editor shell
/// (<c>ShiguangMdCore.fnv1a64</c>) agrees bit for bit. Used as the
/// per-block render cache key; a collision can at worst serve a stale
/// block render, never corrupt the source (the source is the truth).
/// Rendered as a zero-padded 16-char lowercase hex string, matching
/// the JS side.
/// </summary>
public static class Fnv1a64
{
    private const ulong OffsetBasis = 14695981039346656037UL; // 0xcbf29ce484222325
    private const ulong Prime = 1099511628211UL;              // 0x100000001b3

    public static string Hash(string text)
    {
        var hash = OffsetBasis;
        foreach (var unit in text)
        {
            hash ^= (byte)(unit & 0xFF);
            hash *= Prime;
            hash ^= (byte)((unit >> 8) & 0xFF);
            hash *= Prime;
        }

        return hash.ToString("x16");
    }
}
