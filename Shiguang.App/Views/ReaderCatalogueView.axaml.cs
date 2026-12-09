using Avalonia;
using Avalonia.Controls;
using FuX.Core.Aot.Localization;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Shiguang.App.Reader;
using Shiguang.Core.Entities;

namespace Shiguang.App.Views;

/// <summary>
/// The catalogue page (visual spec §1.4): a PAPER-themed full page —
/// the one surface that follows the reading theme. The current
/// chapter carries the accent bar and accent title; chapters before
/// it read as read (secondary ink), chapters after as unread. Rows
/// are built through a data template so the ListBox virtualizes long
/// books (a 1,600-chapter EPUB stays scrollable).
/// </summary>
public partial class ReaderCatalogueView : UserControl
{
    private Action<int>? _onJump;
    private bool _suppressSelection;

    public ReaderCatalogueView()
    {
        InitializeComponent();
        BackButton.Click += (_, _) => CloseRequested?.Invoke();
        ChapterList.SelectionChanged += OnSelectionChanged;
    }

    public event Action? CloseRequested;

    public void Configure(
        string bookTitle,
        string bookAuthor,
        IReadOnlyList<ReaderChapterRecord> chapters,
        int currentIndex,
        ReaderThemeTokens tokens,
        Action<int> onJump)
    {
        _onJump = onJump;

        Background = tokens.Paper;
        BackButton.Foreground = tokens.Ink;
        BookTitleText.Text = bookTitle;
        BookTitleText.Foreground = tokens.Ink;
        var localizer = LocalizationService.Instance;
        BookMetaText.Text = string.IsNullOrWhiteSpace(bookAuthor)
            ? localizer.GetFormatString("Reader.ChapterCount", chapters.Count)
            : localizer.GetFormatString("Reader.ChapterMeta", bookAuthor, chapters.Count);
        BookMetaText.Foreground = tokens.InkSecondary;
        ProgressText.Text = chapters.Count > 0 ? $"{currentIndex + 1} / {chapters.Count}" : string.Empty;
        ProgressText.Foreground = tokens.InkSecondary;

        ChapterList.ItemTemplate = CreateRowTemplate(currentIndex, tokens);
        _suppressSelection = true;
        ChapterList.ItemsSource = chapters;
        ChapterList.SelectedIndex = currentIndex;
        _suppressSelection = false;

        if (currentIndex >= 0 && currentIndex < chapters.Count)
        {
            var target = chapters[currentIndex];
            Dispatcher.UIThread.Post(() => ChapterList.ScrollIntoView(target), DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// The catalogue's row template (a public seam so the template
    /// contract is testable without a TopLevel — the same pattern as
    /// ReaderScrollTap). The template MUST tolerate a null item:
    /// when the posted ScrollIntoView targets a chapter far from the
    /// realized range, the VirtualizingStackPanel recycles every
    /// realized container, and clearing a container pushes a null
    /// through its content binding into the template (Avalonia's
    /// container-clearing path). Dereferencing it crashed the app
    /// on device whenever the catalogue opened deep into a long book
    /// (B2 fix round 2, defect 2 — reproduced end-to-end with the
    /// real 《黎明之剑》: NRE in the row builder, via
    /// ItemsPresenter.ScrollIntoView → RecycleAllElements →
    /// ClearContainerForItemOverride → ContentPresenter rebuild).
    /// </summary>
    public static FuncDataTemplate<ReaderChapterRecord> CreateRowTemplate(int currentIndex, ReaderThemeTokens tokens) =>
        new((chapter, _) => BuildRow(chapter, currentIndex, tokens));

    private static Control BuildRow(ReaderChapterRecord? chapter, int currentIndex, ReaderThemeTokens tokens)
    {
        // Null item (container recycling, see CreateRowTemplate): a
        // same-height placeholder keeps the recycle layout-stable;
        // the container is being discarded anyway.
        if (chapter is null)
        {
            return new Grid { Height = 48 };
        }

        // Chapters arrive in ordinal order, so the ordinal IS the
        // list index (the session's chapter index space).
        var index = chapter.Ordinal;
        var isCurrent = index == currentIndex;
        var titleBrush = isCurrent
            ? tokens.AccentOnPaper
            : index < currentIndex
                ? tokens.InkSecondary
                : tokens.Ink;
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("3,*"),
            Height = 48,
        };
        if (isCurrent)
        {
            grid.Children.Add(new Border { Background = tokens.AccentOnPaper });
        }

        var title = new TextBlock
        {
            Text = chapter.Title,
            FontSize = 14,
            Foreground = titleBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(13, 0, 16, 0),
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        return grid;
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection || ChapterList.SelectedIndex < 0)
        {
            return;
        }

        _onJump?.Invoke(ChapterList.SelectedIndex);
    }
}
