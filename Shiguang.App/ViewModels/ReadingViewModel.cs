using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.App.Theming;
using Shiguang.App.Views;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>
/// The reading view's state (Phase 2 package F): one entry rendered
/// as a standalone read-only document — no editing tools, just the
/// typeset content. Rich-text entries resolve their stored HTML
/// through the document service (attachment images become data URIs);
/// Markdown entries render through the Markdown render service. The
/// document carries the active theme palette and the user's editor
/// font settings.
/// </summary>
public sealed partial class ReadingViewModel : LocalizedViewModelBase
{
    private ReadingViewModel(
        string title, string metaText, string documentHtml, DateOnly diaryDate, IFuXLocalizer localizer)
        : base(localizer)
    {
        Title = title;
        MetaText = metaText;
        DocumentHtml = documentHtml;
        DiaryDate = diaryDate;
    }

    public DateOnly DiaryDate { get; }

    /// <summary>「这一天」消费卡：查看流水 (shell opens the ledger).</summary>
    public event EventHandler? DayCardLedgerRequested;

    [ObservableProperty]
    private bool _hasDayCard;

    [ObservableProperty]
    private string _dayCardTotalText = string.Empty;

    [ObservableProperty]
    private bool _dayCardAmountsHidden;

    [ObservableProperty]
    private IReadOnlyList<AccountingTxItemViewModel> _dayCardItems = [];

    private string _dayCardRawTotal = string.Empty;
    private IReadOnlyList<AccountingTxItemViewModel> _dayCardRawItems = [];

    /// <summary>Attach the day card (null = locked / no entries: card stays hidden).</summary>
    public void SetDayCard(AccountingDayCard? card)
    {
        if (card is null)
        {
            HasDayCard = false;
            DayCardItems = [];
            DayCardTotalText = string.Empty;
            return;
        }

        _dayCardRawTotal = card.TotalText;
        _dayCardRawItems = card.Items;
        DayCardAmountsHidden = card.AmountsHidden;
        ApplyDayCardVisibility();
        HasDayCard = true;
    }

    [RelayCommand]
    private void ToggleDayCardAmounts()
    {
        DayCardAmountsHidden = !DayCardAmountsHidden;
        ApplyDayCardVisibility();
    }

    [RelayCommand]
    private void OpenDayCardLedger() => DayCardLedgerRequested?.Invoke(this, EventArgs.Empty);

    private void ApplyDayCardVisibility()
    {
        var hidden = Localizer.GetString("Accounting.Hidden");
        DayCardTotalText = DayCardAmountsHidden ? hidden : _dayCardRawTotal;
        DayCardItems = DayCardAmountsHidden
            ? _dayCardRawItems
                .Select(i => new AccountingTxItemViewModel
                {
                    Id = i.Id, Title = i.Title, Subtitle = i.Subtitle,
                    AmountText = hidden, IconPath = i.IconPath,
                })
                .ToList()
            : _dayCardRawItems;
    }

    public string Title { get; }

    public string MetaText { get; }

    /// <summary>The full standalone HTML document for the reading WebView.</summary>
    public string DocumentHtml { get; }

    public static ReadingViewModel Create(
        DiaryEntry entry,
        IEditorDocumentService documentService,
        IMarkdownRenderService markdownRenderer,
        EditorPalette palette,
        string fontFamily,
        int fontSize,
        IFuXLocalizer? localizer = null)
    {
        var l = localizer ?? LocalizationService.Instance;
        var fragment = entry.EditorMode == EntryEditorMode.Markdown
            ? markdownRenderer.RenderPreview(documentService.ToDisplayMarkdown(entry.Content))
            : documentService.ToEditableHtml(entry.Content);
        var document = HtmlDocumentBuilder.BuildReadingDocument(fragment, palette, fontFamily, fontSize);
        var title = UiFormat.Title(l, entry.Title);
        var meta = UiFormat.DateWithWeekday(l, entry.DiaryDate);
        return new ReadingViewModel(title, meta, document, entry.DiaryDate, l);
    }
}
