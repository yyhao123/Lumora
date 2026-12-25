using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

public interface IDiaryTimelineService
{
    /// <summary>
    /// Live entries grouped by DiaryDate, newest date first (the
    /// eDiary-style timeline stream). Built from metadata: bodies are
    /// decrypted only for the first-screen snippets; the rest carry
    /// <see cref="Shiguang.Core.Entries.DiaryTimelineEntry.NeedsSnippet"/>.
    /// Pass a shared metadata snapshot (one unlock refresh reads the
    /// library once for every surface) or null to read it here.
    /// </summary>
    Task<IReadOnlyList<DiaryTimelineDay>> GetTimelineAsync(
        IReadOnlyList<Shiguang.Core.Entities.DiaryEntry>? snapshot = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Snippets for the given ids, decrypting only those bodies.
    /// Missing/deleted ids are absent; locked encrypted rows map to
    /// the 「已加密」 marker, undecryptable rows to 「无法解密」.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, string>> HydrateSnippetsAsync(
        IReadOnlyCollection<Guid> entryIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
}
