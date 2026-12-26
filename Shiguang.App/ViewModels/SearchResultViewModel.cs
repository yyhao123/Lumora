using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Entries;

namespace Shiguang.App.ViewModels;

/// <summary>One run of snippet text; matched runs are highlighted.</summary>
public sealed class SnippetSegmentViewModel
{
    public SnippetSegmentViewModel(string text, bool isHighlight)
    {
        Text = text;
        IsHighlight = isHighlight;
    }

    public string Text { get; }

    public bool IsHighlight { get; }

    public string FontWeight => IsHighlight ? "Bold" : "Normal";
}

/// <summary>
/// A search result row: title/date header plus the snippet split into
/// highlighted segments around every keyword occurrence.
/// </summary>
public sealed class SearchResultViewModel : ViewModelBase
{
    private readonly DiarySearchResult _result;
    private readonly IFuXLocalizer _localizer;

    public SearchResultViewModel(DiarySearchResult result, string keyword, IFuXLocalizer? localizer = null)
    {
        _result = result;
        _localizer = localizer ?? LocalizationService.Instance;
        EntryId = result.EntryId;
        IsEncrypted = result.IsEncrypted;
        DecryptionFailed = result.DecryptionFailed;
        // Phase 3 B4 (§六.4): an undecryptable hit renders
        // 「无法解密」 and a locked encrypted hit renders 「已加密」
        // as its snippet — never an empty row, never ciphertext.
        Segments = result.DecryptionFailed
            ? [new SnippetSegmentViewModel(Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.UndecryptableSnippet, false)]
            : result.IsEncrypted && string.IsNullOrEmpty(result.Preview)
                ? [new SnippetSegmentViewModel(Shiguang.Core.DiaryEncryption.DiaryEncryptionCopy.EncryptedSnippet, false)]
                : BuildSegments(result.Preview, keyword);
        ApplyLanguage();
    }

    public Guid EntryId { get; }

    /// <summary>Owning directory — search spans all directories, so hits are labelled.</summary>
    public string DirectoryName => _result.DirectoryName;

    public bool HasDirectoryName => DirectoryName.Length > 0;

    /// <summary>True when the hit row is ciphertext (locked or unlocked).</summary>
    public bool IsEncrypted { get; }

    /// <summary>True when the hit row's ciphertext fails authentication.</summary>
    public bool DecryptionFailed { get; }

    public string Title { get; private set; } = string.Empty;

    public string DateText { get; private set; } = string.Empty;

    public string MoodText { get; private set; } = string.Empty;

    public void ApplyLanguage()
    {
        Title = UiFormat.Title(_localizer, _result.Title);
        DateText = UiFormat.Date(_localizer, _result.DiaryDate);
        MoodText = string.IsNullOrWhiteSpace(_result.Mood) ? string.Empty : UiFormat.Mood(_localizer, _result.Mood);
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(DateText));
        OnPropertyChanged(nameof(MoodText));
        OnPropertyChanged(nameof(HasMood));
    }

    public bool HasMood => MoodText.Length > 0;

    public IReadOnlyList<SnippetSegmentViewModel> Segments { get; }

    private static IReadOnlyList<SnippetSegmentViewModel> BuildSegments(string preview, string keyword)
    {
        if (string.IsNullOrEmpty(preview))
        {
            return [];
        }

        if (string.IsNullOrWhiteSpace(keyword))
        {
            return [new SnippetSegmentViewModel(preview, false)];
        }

        var segments = new List<SnippetSegmentViewModel>();
        var position = 0;
        while (position < preview.Length)
        {
            var index = preview.IndexOf(keyword, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                segments.Add(new SnippetSegmentViewModel(preview[position..], false));
                break;
            }

            if (index > position)
            {
                segments.Add(new SnippetSegmentViewModel(preview[position..index], false));
            }

            segments.Add(new SnippetSegmentViewModel(preview.Substring(index, keyword.Length), true));
            position = index + keyword.Length;
        }

        return segments;
    }
}
