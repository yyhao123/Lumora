namespace Shiguang.Core.Reader.Layout;

/// <summary>
/// The layout cache window (design §2.5): the current chapter and its
/// immediate neighbours, nothing more. The cache is the SINGLE
/// release point for chapter layouts — entries leaving the window,
/// or invalidated by a fingerprint/theme change, are disposed here
/// and nowhere else; renderers only borrow.
/// </summary>
public sealed class ChapterLayoutCache : IDisposable
{
    private sealed class Entry
    {
        public required ChapterLayout Layout { get; init; }
        public required LayoutFingerprint Fingerprint { get; init; }
        public required string ThemeId { get; init; }
    }

    private readonly Dictionary<int, Entry> _entries = [];
    private bool _disposed;

    public int Count => _entries.Count;

    /// <summary>
    /// Returns the cached layout for a chapter when it matches the
    /// requested metric fingerprint AND theme; a mismatch is a miss
    /// (the stale entry stays until <see cref="RetainWindow"/> or
    /// <see cref="InvalidateAll"/> disposes it — callers changing
    /// settings/theme invalidate explicitly, per design §3.5/§7.2).
    /// </summary>
    public ChapterLayout? TryGet(int chapterIndex, LayoutFingerprint fingerprint, string themeId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _entries.TryGetValue(chapterIndex, out var entry)
            && entry.Fingerprint.Equals(fingerprint)
            && string.Equals(entry.ThemeId, themeId, StringComparison.Ordinal)
                ? entry.Layout
                : null;
    }

    public void Put(int chapterIndex, ChapterLayout layout, LayoutFingerprint fingerprint, string themeId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(layout);
        if (_entries.TryGetValue(chapterIndex, out var old))
        {
            old.Layout.Dispose();
        }

        _entries[chapterIndex] = new Entry { Layout = layout, Fingerprint = fingerprint, ThemeId = themeId };
    }

    /// <summary>Keeps [center−1, center+1] and disposes everything outside the window.</summary>
    public void RetainWindow(int centerChapterIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var chapterIndex in _entries.Keys.ToList())
        {
            if (chapterIndex < centerChapterIndex - 1 || chapterIndex > centerChapterIndex + 1)
            {
                _entries[chapterIndex].Layout.Dispose();
                _entries.Remove(chapterIndex);
            }
        }
    }

    /// <summary>Disposes every entry (settings change, theme change, book switch — design §2.5).</summary>
    public void InvalidateAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        foreach (var entry in _entries.Values)
        {
            entry.Layout.Dispose();
        }

        _entries.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var entry in _entries.Values)
        {
            entry.Layout.Dispose();
        }

        _entries.Clear();
    }
}
