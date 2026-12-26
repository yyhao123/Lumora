using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Entities;
using Shiguang.Infrastructure.Data;

namespace Shiguang.App.ViewModels;

/// <summary>
/// One row of the desktop middle column's entry list (redesign): the
/// flat <see cref="DiaryEntry"/> projected into display shape — title,
/// a "date · weekday · time" line, a plain-text snippet and a quiet
/// meta line. Selection is mirrored from the diary list so the row can
/// draw the amber selection marker without the view reaching into the
/// shared list view-model.
/// </summary>
public sealed partial class DiaryEntryListItemViewModel : ViewModelBase
{
    [ObservableProperty]
    private bool _isSelected;

    public DiaryEntryListItemViewModel(
        DiaryEntry entry, IFuXLocalizer localizer, Func<Guid?, string?> categoryNameResolver,
        Func<Guid, string?>? aiClientNameResolver = null,
        Func<Guid, string?>? directoryBadgeResolver = null)
    {
        Entry = entry;
        Title = UiFormat.Title(localizer, entry.Title);
        DateText = $"{UiFormat.DateWithWeekday(localizer, entry.DiaryDate)} · {entry.UpdatedAt.LocalDateTime:HH:mm}";

        var plain = entry.EditorMode == EntryEditorMode.Markdown
            ? Core.Text.MarkdownPlainText.Strip(entry.Content)
            : TextStatistics.ToPlainText(entry.Content);

        // Phase 3 B4 (§五.3/§六.4): a locked encrypted row shows
        // 「已加密」, an undecryptable row shows 「无法解密」 — never
        // an empty snippet and never ciphertext (the repository never
        // hands base64 to the UI). Same rule as the timeline and the
        // mobile cards (B3).
        Snippet = entry.DecryptionFailed
            ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.UndecryptableSnippet
            : entry.IsEncrypted && string.IsNullOrEmpty(entry.Content)
                ? Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.EncryptedSnippet
                : CollapsedSnippet(plain);

        var meta = new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.Mood))
        {
            meta.Add(UiFormat.Mood(localizer, entry.Mood));
        }

        if (!string.IsNullOrWhiteSpace(entry.Weather))
        {
            meta.Add(UiFormat.Weather(localizer, entry.Weather));
        }

        if (categoryNameResolver(entry.CategoryId) is { Length: > 0 } categoryName)
        {
            meta.Add(categoryName);
        }

        meta.Add(localizer.GetFormatString("Format.Words", entry.WordCount));
        MetaText = string.Join("  ·  ", meta);

        // Knowledge entries mixed into the list (「只看日记」 off)
        // carry their directory as a badge; diary entries don't.
        DirectoryBadgeText = directoryBadgeResolver?.Invoke(entry.DirectoryId)
            ?? string.Empty;
        IsPinned = entry.IsPinned;
        PinText = localizer.GetString("Diary.Editor.Pin");
        // AI-written entries carry a visible provenance badge so they
        // are never mistaken for the user's own writing.
        if (EntrySources.TryGetAiClientId(entry.Source, out var aiClientId))
        {
            var clientName = aiClientNameResolver?.Invoke(aiClientId);
            SourceBadgeText = clientName is null
                ? localizer.GetString("Dir.SourceAiUnknown")
                : string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    localizer.GetString("Dir.SourceAi"), clientName);
        }
    }

    public DiaryEntry Entry { get; }

    public string Title { get; }

    public string DateText { get; }

    public string Snippet { get; }

    public string MetaText { get; }

    public bool IsPinned { get; }

    public string PinText { get; }

    public string SourceBadgeText { get; } = string.Empty;

    public bool HasSourceBadge => SourceBadgeText.Length > 0;

    public string DirectoryBadgeText { get; } = string.Empty;

    public bool HasDirectoryBadge => DirectoryBadgeText.Length > 0;

    private static string CollapsedSnippet(string plain)
    {
        var collapsed = string.Join(" ", plain.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= 90 ? collapsed : collapsed[..90].TrimEnd() + "…";
    }
}

/// <summary>
/// A relative-day bucket of the desktop entry list （今天 / 昨天 / 更早）.
/// </summary>
public sealed class DiaryEntryGroupViewModel
{
    public DiaryEntryGroupViewModel(string title, string totalText, IEnumerable<DiaryEntryListItemViewModel> items)
    {
        Title = title;
        TotalText = totalText;
        Items = new ObservableCollection<DiaryEntryListItemViewModel>(items);
    }

    public string Title { get; }

    public string TotalText { get; }

    public ObservableCollection<DiaryEntryListItemViewModel> Items { get; }
}
