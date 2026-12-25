using Shiguang.Core.Attachments;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Platform;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.Tests;

/// <summary>
/// Hand-written in-memory fakes for the mobile view-model tests — the
/// first ViewModel-layer tests in the repo (architecture review item #1
/// asked for exactly this: the DIP interface layer already made them
/// possible). List methods mirror the repository contract: soft-deleted
/// entries are excluded, pinned first, then most recently updated first.
/// </summary>
internal sealed class FakeDiaryRepository : IDiaryRepository
{
    public List<DiaryEntry> Entries { get; } = [];

    public DiaryBook Book { get; set; } = new()
    {
        Name = "My Diary",
        CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)
    };

    public Task<IReadOnlyList<DiaryEntry>> ListAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryEntry>>(Live());
    }

    public Task<DiaryBook> GetDefaultBookAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Book);
    }

    public Task RenameBookAsync(Guid bookId, string name, CancellationToken cancellationToken = default)
    {
        if (Book.Id == bookId)
        {
            Book.Name = name;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DiaryEntry>> ListByDateAsync(DateOnly date, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryEntry>>(Live().Where(entry => entry.DiaryDate == date).ToList());
    }

    public Task<IReadOnlyList<DiaryEntry>> ListFilteredAsync(DiaryListFilter filter, CancellationToken cancellationToken = default)
    {
        IEnumerable<DiaryEntry> results = Live();
        if (filter.FavoritesOnly)
        {
            results = results.Where(entry => entry.IsFavorite);
        }

        return Task.FromResult<IReadOnlyList<DiaryEntry>>(results.ToList());
    }

    public Task<DiaryEntry?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Entries.FirstOrDefault(entry => entry.Id == id && entry.DeletedAt is null));
    }

    public Task SaveAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
    {
        var index = Entries.FindIndex(existing => existing.Id == entry.Id);
        if (index >= 0)
        {
            Entries[index] = entry;
        }
        else
        {
            Entries.Add(entry);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Phase 3 B2 metadata path: copies metadata fields only, leaving
    /// <see cref="DiaryEntry.Content"/>, <see
    /// cref="DiaryEntry.IsEncrypted"/> and <see
    /// cref="DiaryEntry.WordCount"/> exactly as stored — the property
    /// the real repository's byte-identical-ciphertext test pins.
    /// </summary>
    public Task UpdateMetadataAsync(DiaryEntry entry, CancellationToken cancellationToken = default)
    {
        var stored = Entries.FirstOrDefault(existing => existing.Id == entry.Id);
        if (stored is not null)
        {
            stored.Title = entry.Title;
            stored.DiaryDate = entry.DiaryDate;
            stored.BookId = entry.BookId;
            stored.CategoryId = entry.CategoryId;
            stored.Mood = entry.Mood;
            stored.Weather = entry.Weather;
            stored.IsPinned = entry.IsPinned;
            stored.IsFavorite = entry.IsFavorite;
            stored.DeletedAt = entry.DeletedAt;
            stored.EditorMode = entry.EditorMode;
            stored.UpdatedAt = DateTimeOffset.UtcNow;
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entry = Entries.FirstOrDefault(existing => existing.Id == id);
        if (entry is not null)
        {
            entry.DeletedAt = DateTimeOffset.UtcNow;
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DiaryEntry>> ListDeletedAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryEntry>>(Entries
            .Where(entry => entry.DeletedAt is not null)
            .OrderByDescending(entry => entry.DeletedAt)
            .ToList());
    }

    public Task RestoreAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entry = Entries.FirstOrDefault(existing => existing.Id == id);
        if (entry is not null)
        {
            entry.DeletedAt = null;
        }

        return Task.CompletedTask;
    }

    public Task DeletePermanentlyAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // Mirror the real repository's guard: only recycled entries purge.
        var entry = Entries.FirstOrDefault(existing => existing.Id == id);
        if (entry is { DeletedAt: not null })
        {
            Entries.Remove(entry);
        }

        return Task.CompletedTask;
    }

    /// <summary>Ids erased via the blank-draft discard path (no recycle-bin row left).</summary>
    public List<Guid> DiscardedIds { get; } = [];

    /// <summary>When set, DiscardEntryAsync waits on it (write-lock wait behind sync).</summary>
    public TaskCompletionSource? DiscardGate { get; set; }

    public async Task<bool> DiscardEntryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        if (DiscardGate is not null)
        {
            await DiscardGate.Task.WaitAsync(cancellationToken);
        }

        var entry = Entries.FirstOrDefault(existing => existing.Id == id);
        if (entry is null)
        {
            return false;
        }

        Entries.Remove(entry);
        DiscardedIds.Add(id);
        return true;
    }

    private List<DiaryEntry> Live()
    {
        return Entries
            .Where(entry => entry.DeletedAt is null)
            .OrderByDescending(entry => entry.IsPinned)
            .ThenByDescending(entry => entry.UpdatedAt)
            .ToList();
    }
}

internal sealed class FakeTimelineService : IDiaryTimelineService
{
    public List<DiaryTimelineDay> Days { get; } = [];

    public Task<IReadOnlyList<DiaryTimelineDay>> GetTimelineAsync(IReadOnlyList<DiaryEntry>? snapshot = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryTimelineDay>>(Days);
    }
}

internal sealed class FakeStatisticsService : IDiaryStatisticsService
{
    public List<DiaryEntry> OnThisDay { get; } = [];

    public Task<DiaryStatistics> GetStatisticsAsync(DateOnly today, IReadOnlyList<DiaryEntry>? snapshot = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(new DiaryStatistics(0, 0, 0, 0, 0));
    }

    public Task<IReadOnlyList<DiaryEntry>> GetOnThisDayAsync(DateOnly today, IReadOnlyList<DiaryEntry>? snapshot = null, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryEntry>>(OnThisDay);
    }
}

internal sealed class FakeAttachmentRepository : IAttachmentRepository
{
    /// <summary>Attachments the fake pretends are stored, keyed by id (attachment-open tests).</summary>
    public Dictionary<Guid, DiaryAttachment> ById { get; } = [];

    public Task<DiaryAttachment?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ById.TryGetValue(id, out var attachment) ? attachment : null);
    }

    public Task<IReadOnlyList<DiaryAttachment>> ListByEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryAttachment>>(
            ById.Values.Where(attachment => attachment.DiaryEntryId == entryId).ToList());
    }

    public Task SaveAsync(DiaryAttachment attachment, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }
}

internal sealed class FakeTagRepository : IDiaryTagRepository
{
    public List<DiaryTag> Tags { get; } = [];

    /// <summary>Live entry → tag assignments, mutated by Assign/Remove like the real repository's join table.</summary>
    public HashSet<(Guid EntryId, Guid TagId)> Assignments { get; } = [];

    public Task<IReadOnlyList<DiaryTag>> ListAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryTag>>(Tags);
    }

    public Task<DiaryTag> GetOrCreateAsync(string name, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        var existing = Tags.FirstOrDefault(tag => string.Equals(tag.Name, trimmed, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return Task.FromResult(existing);
        }

        var tag = new DiaryTag { Name = trimmed };
        Tags.Add(tag);
        return Task.FromResult(tag);
    }

    public Task AssignAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default)
    {
        Assignments.Add((entryId, tagId));
        return Task.CompletedTask;
    }

    public Task RemoveAsync(Guid entryId, Guid tagId, CancellationToken cancellationToken = default)
    {
        Assignments.Remove((entryId, tagId));
        return Task.CompletedTask;
    }

    public Task<int> CountTagsByEntryAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Assignments.Count(assignment => assignment.EntryId == entryId));
    }

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<string>>> GetTagNamesByEntryAsync(CancellationToken cancellationToken = default)
    {
        var names = Assignments
            .GroupBy(assignment => assignment.EntryId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<string>)group
                    .Select(assignment => Tags.FirstOrDefault(tag => tag.Id == assignment.TagId)?.Name)
                    .Where(name => name is not null)
                    .Cast<string>()
                    .ToList());
        return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<string>>>(names);
    }
}

/// <summary>Records share requests instead of presenting a share UI.</summary>
internal sealed class RecordingShareService : IShareService
{
    public List<(string Title, string Text)> Shared { get; } = [];

    public bool Result { get; set; } = true;

    public Task<bool> ShareTextAsync(string title, string text, CancellationToken cancellationToken = default)
    {
        Shared.Add((title, text));
        return Task.FromResult(Result);
    }
}

/// <summary>Records clipboard copies, keeping plain and sensitive copies apart.</summary>
internal sealed class RecordingClipboardService : ISecureClipboardService
{
    public List<string> PlainCopies { get; } = [];

    public List<string> SensitiveCopies { get; } = [];

    public Task CopyTextAsync(string text, CancellationToken cancellationToken = default)
    {
        PlainCopies.Add(text);
        return Task.CompletedTask;
    }

    public Task CopySensitiveTextAsync(string text, CancellationToken cancellationToken = default)
    {
        SensitiveCopies.Add(text);
        return Task.CompletedTask;
    }
}

internal sealed class FakeSearchService : IDiarySearchService
{
    public List<DiarySearchResult> Results { get; } = [];

    public string? LastKeyword { get; private set; }

    public DiarySearchQuery? LastQuery { get; private set; }

    public Task<IReadOnlyList<DiarySearchResult>> SearchAsync(string keyword, CancellationToken cancellationToken = default)
    {
        LastKeyword = keyword;
        return Task.FromResult<IReadOnlyList<DiarySearchResult>>(Results);
    }

    public Task<IReadOnlyList<DiarySearchResult>> SearchAsync(DiarySearchQuery query, CancellationToken cancellationToken = default)
    {
        LastKeyword = query.Keyword;
        LastQuery = query;
        return Task.FromResult<IReadOnlyList<DiarySearchResult>>(Results);
    }
}

/// <summary>Records text-file exports (filename + content) instead of writing them.</summary>
internal sealed class RecordingExportFileService : IExportFileService
{
    public List<(string FileName, string Content)> Saved { get; } = [];

    public string? ResultPath { get; set; } = "Download/ShiguangExports/export.md";

    public Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default)
    {
        Saved.Add((fileName, content));
        return Task.FromResult(ResultPath);
    }
}

/// <summary>Simulates a cancelled picker by default (every pick
/// returns nothing); tests that exercise a successful pick set
/// <see cref="PickedContent"/>.</summary>
internal sealed class FakeFilePickerService : IFilePickerService
{
    public PickedFileContent? PickedContent { get; set; }

    public FilePickerRequest? LastContentRequest { get; private set; }

    public Task<IReadOnlyList<string>> PickFilesAsync(FilePickerRequest request, CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<string>>([]);
    }

    public Task<PickedFileContent?> PickFileContentAsync(FilePickerRequest request, CancellationToken cancellationToken = default)
    {
        LastContentRequest = request;
        return Task.FromResult(PickedContent);
    }
}

internal sealed class FakeDocumentService : IEditorDocumentService
{
    public EditorDocumentStatus GetStatus(string content, bool isDirty)
    {
        return new EditorDocumentStatus(content.Length, 0, 1, isDirty, isDirty ? "Draft" : "Saved");
    }

    public EditorDocumentStatus GetMarkdownStatus(string markdownSource, bool isDirty)
    {
        return new EditorDocumentStatus(markdownSource.Length, 0, 1, isDirty, isDirty ? "Draft" : "Saved");
    }

    public string ToEditableHtml(string storedContent)
    {
        return storedContent;
    }

    public string NormalizeStoredHtml(string editorHtml)
    {
        return editorHtml;
    }

    public string ToDisplayMarkdown(string storedMarkdown) => storedMarkdown;

    public string FromDisplayMarkdown(string displayMarkdown, Guid? entryId = null) => displayMarkdown;

    public string? ToDisplayImageDataUri(string storedSource) => null;
}

internal sealed class FakeAttachmentStorageService : IAttachmentStorageService
{
    /// <summary>Every SaveFileAsync call, in order (entry, display name, content type, byte count).</summary>
    public List<(Guid EntryId, string FileName, string ContentType, long Bytes)> SavedFiles { get; } = [];

    /// <summary>Every SaveImageAsync call's byte count, in order (photo-flow tests).</summary>
    public List<long> SavedImages { get; } = [];

    public async Task<AttachmentSaveResult> SaveImageAsync(Guid entryId, Stream content, CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        SavedImages.Add(copy.Length);
        return new AttachmentSaveResult(Guid.NewGuid(), "image.png", $"attachments/{entryId:N}/image.png", $"/fake/attachments/{entryId:N}/image.png");
    }

    public async Task<AttachmentSaveResult> SaveFileAsync(Guid entryId, Stream content, string fileName, string contentType, CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, cancellationToken);
        if (copy.Length > Shiguang.Core.Attachments.AttachmentLimits.MaxFileSizeBytes)
        {
            throw new Shiguang.Core.Attachments.AttachmentTooLargeException(Shiguang.Core.Attachments.AttachmentLimits.MaxFileSizeBytes);
        }

        SavedFiles.Add((entryId, fileName, contentType, copy.Length));
        return new AttachmentSaveResult(Guid.NewGuid(), fileName, $"attachments/{entryId:N}/{fileName}", $"/fake/attachments/{entryId:N}/{fileName}");
    }
}

internal sealed class FakeSettingsService : ISettingsService
{
    private readonly Dictionary<string, object?> _values = [];

    public event EventHandler<string>? SettingsChanged;

    public Task<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_values.TryGetValue(key, out var value) && value is T typed ? typed : defaultValue);
    }

    public Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        _values[key] = value;
        SettingsChanged?.Invoke(this, key);
        return Task.CompletedTask;
    }
}

internal sealed class FakeCategoryRepository : IDiaryCategoryRepository
{
    public List<DiaryCategory> Categories { get; } = [];

    public Task<IReadOnlyList<DiaryCategory>> ListAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IReadOnlyList<DiaryCategory>>([.. Categories]);
    }

    public Task<DiaryCategory> CreateAsync(string name, CancellationToken cancellationToken = default)
    {
        var category = new DiaryCategory { Name = name };
        Categories.Add(category);
        return Task.FromResult(category);
    }

    public Task RenameAsync(Guid id, string name, CancellationToken cancellationToken = default)
    {
        var category = Categories.FirstOrDefault(item => item.Id == id);
        if (category is not null)
        {
            category.Name = name;
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Categories.RemoveAll(item => item.Id == id);
        return Task.CompletedTask;
    }
}

internal sealed class FakeTemplateService : ITemplateService
{
    public List<DiaryTemplate> Templates { get; } = [];

    /// <summary>When set, ListAsync throws it (locked/corrupt template store).</summary>
    public Exception? ListFailure { get; set; }

    /// <summary>When set, ListAsync waits on it (write-lock wait) honoring cancellation.</summary>
    public TaskCompletionSource? ListGate { get; set; }

    /// <summary>When set, GetDefaultAsync throws it (locked/corrupt template store).</summary>
    public Exception? DefaultFailure { get; set; }

    /// <summary>When set, GetDefaultAsync waits on it (write-lock wait) honoring cancellation.</summary>
    public TaskCompletionSource? DefaultGate { get; set; }

    public async Task<IReadOnlyList<DiaryTemplate>> ListAsync(CancellationToken cancellationToken = default)
    {
        if (ListFailure is not null)
        {
            throw ListFailure;
        }

        if (ListGate is not null)
        {
            await ListGate.Task.WaitAsync(cancellationToken);
        }

        return Templates.ToList();
    }

    public Task<DiaryTemplate?> GetAsync(Guid id, CancellationToken cancellationToken = default)
        => Task.FromResult(Templates.FirstOrDefault(template => template.Id == id));

    public async Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default)
    {
        if (DefaultFailure is not null)
        {
            throw DefaultFailure;
        }

        if (DefaultGate is not null)
        {
            await DefaultGate.Task.WaitAsync(cancellationToken);
        }

        return Templates.FirstOrDefault(template => template.IsDefault);
    }

    public Task<DiaryTemplate> CreateAsync(string name, string content, CancellationToken cancellationToken = default)
    {
        var template = new DiaryTemplate(
            Guid.NewGuid(), null, name, content, false, false, Templates.Count,
            DateTimeOffset.Now, DateTimeOffset.Now);
        Templates.Add(template);
        return Task.FromResult(template);
    }

    public Task UpdateAsync(DiaryTemplate template, CancellationToken cancellationToken = default)
    {
        var index = Templates.FindIndex(existing => existing.Id == template.Id);
        if (index >= 0)
        {
            Templates[index] = template;
        }

        return Task.CompletedTask;
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        Templates.RemoveAll(template => template.Id == id);
        return Task.CompletedTask;
    }

    public Task SetDefaultAsync(Guid? id, CancellationToken cancellationToken = default)
    {
        for (var i = 0; i < Templates.Count; i++)
        {
            Templates[i] = Templates[i] with { IsDefault = Templates[i].Id == id };
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeBiometricUnlockService : IBiometricUnlockService
{
    public BiometricAvailability Availability { get; set; } = BiometricAvailability.Available;

    public Queue<BiometricAuthOutcome> Outcomes { get; } = new();

    public int AuthenticateCallCount { get; private set; }

    public BiometricAvailability GetAvailability() => Availability;

    public Task<BiometricAuthOutcome> AuthenticateAsync(
        string title,
        string negativeButtonText,
        CancellationToken cancellationToken = default)
    {
        AuthenticateCallCount++;
        return Task.FromResult(Outcomes.Count > 0 ? Outcomes.Dequeue() : BiometricAuthOutcome.Cancelled);
    }
}

/// <summary>
/// Scriptable notification channel for the reminder tests: capability
/// and permission are set per scenario, a permission request flips the
/// state to <see cref="RequestResult"/>, and every desired-alarm set
/// handed to the platform is recorded verbatim for assertions.
/// </summary>
internal sealed class FakeNotificationService : INotificationService
{
    public NotificationCapability CapabilityValue { get; set; } = NotificationCapability.Supported;

    public NotificationPermissionState PermissionState { get; set; } = NotificationPermissionState.Granted;

    public NotificationPermissionState RequestResult { get; set; } = NotificationPermissionState.Granted;

    public int RequestPermissionCallCount { get; private set; }

    public List<IReadOnlyList<ReminderAlarm>> AlarmUpdates { get; } = [];

    public Task ShowAsync(string title, string message, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public NotificationCapability Capability => CapabilityValue;

    public NotificationPermissionState GetPermissionState() => PermissionState;

    public Task<NotificationPermissionState> RequestPermissionAsync(CancellationToken cancellationToken = default)
    {
        RequestPermissionCallCount++;
        PermissionState = RequestResult;
        return Task.FromResult(PermissionState);
    }

    public void UpdateReminderAlarms(IReadOnlyList<ReminderAlarm> alarms) => AlarmUpdates.Add(alarms);
}
