using Shiguang.Core.Entries;

namespace Shiguang.Core.Services;

/// <summary>
/// The template library (Phase 2 package B): built-in templates plus
/// user templates, one optional default. Replaces the pre-Phase-2
/// read-only stub interface. See <see cref="DiaryTemplate"/> for the
/// model decisions.
/// </summary>
public interface ITemplateService
{
    /// <summary>All templates, built-ins first, in display order.</summary>
    Task<IReadOnlyList<DiaryTemplate>> ListAsync(CancellationToken cancellationToken = default);

    Task<DiaryTemplate?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>The template the plain "new entry" action applies, if one is marked.</summary>
    Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default);

    /// <summary>Create a user template from stored-format HTML content (e.g. an entry's content).</summary>
    Task<DiaryTemplate> CreateAsync(string name, string content, CancellationToken cancellationToken = default);

    /// <summary>Rename / re-content a USER template. Built-ins are rejected.</summary>
    Task UpdateAsync(DiaryTemplate template, CancellationToken cancellationToken = default);

    /// <summary>Delete a USER template. Built-ins are rejected. Deleting the default clears the default.</summary>
    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Mark one template as the default (null clears the default entirely).</summary>
    Task SetDefaultAsync(Guid? id, CancellationToken cancellationToken = default);
}
