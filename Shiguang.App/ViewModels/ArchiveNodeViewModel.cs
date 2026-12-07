using System.Collections.ObjectModel;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Entries;

namespace Shiguang.App.ViewModels;

public sealed class ArchiveNodeViewModel : ViewModelBase
{
    public ArchiveNodeViewModel(DiaryArchiveNode node, IFuXLocalizer localizer, int level = 0)
    {
        Id = node.Id;
        Level = level;
        Kind = node.Kind;
        Title = node.Kind == DiaryArchiveNodeKind.Entry
            ? UiFormat.Title(localizer, node.Title)
            : node.Title;
        Count = node.Count;
        EntryId = node.EntryId;
        Date = node.Date;
        GuideLevels = [.. Enumerable.Range(0, level)];
        Children = new ObservableCollection<ArchiveNodeViewModel>(
            node.Children.Select(child => new ArchiveNodeViewModel(child, localizer, level + 1)));
    }

    public string Id { get; }

    public int Level { get; }

    public DiaryArchiveNodeKind Kind { get; }

    public string Title { get; }

    public int Count { get; }

    public Guid? EntryId { get; }

    public DateOnly? Date { get; }

    public ObservableCollection<ArchiveNodeViewModel> Children { get; }

    public IReadOnlyList<int> GuideLevels { get; }

    public bool IsEntry => Kind == DiaryArchiveNodeKind.Entry;

    public bool HasCount => Count > 0;

    public string CountText => $"({Count})";

    public string EntryCaption => Date is { } date ? $"{date:dd} - {Title}" : Title;

    public string IconText => Kind switch
    {
        DiaryArchiveNodeKind.Year => "[]",
        DiaryArchiveNodeKind.Month => "[]",
        DiaryArchiveNodeKind.Day => "[]",
        DiaryArchiveNodeKind.Entry => "=",
        _ => "[]"
    };

    public string IconBackground => Kind switch
    {
        DiaryArchiveNodeKind.Year => "#50565A",
        DiaryArchiveNodeKind.Month => "#4A5155",
        DiaryArchiveNodeKind.Day => "#6A5528",
        DiaryArchiveNodeKind.Entry => "#3E474D",
        _ => "#4A4F52"
    };

    public string IconForeground => Kind == DiaryArchiveNodeKind.Day ? "#F3C26B" : "#E6E8EA";

    public string TitleForeground => IsEntry ? "#E6E8EA" : "#D5D8DA";

    public bool ShowConnector => Level > 0;

    public string ConnectorBrush => "#7B8287";

    public bool IsGroup => !IsEntry;

    public string EntryBadgeBackground => "#545B60";

    public string CountForeground => IsEntry ? "#B9BEC2" : "#9FA5A9";
}
