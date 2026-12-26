using System.Collections.ObjectModel;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Entities;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

public sealed class ArchivePanelViewModel : LocalizedViewModelBase
{
    private readonly IDiaryArchiveService _archiveService;

    public ArchivePanelViewModel(IDiaryArchiveService archiveService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _archiveService = archiveService;
    }

    public ObservableCollection<ArchiveNodeViewModel> Nodes { get; } = [];

    /// <summary>Lock cleanup (C2 R4): archive titles leave memory.</summary>
    public void ClearForLock() => Nodes.Clear();

    public async Task LoadAsync(
        IReadOnlyList<DiaryEntry>? snapshot = null,
        Func<Guid, string?>? directoryBadgeResolver = null)
    {
        var nodes = await _archiveService.GetArchiveAsync(snapshot);
        Nodes.Clear();
        foreach (var node in nodes)
        {
            var viewModel = new ArchiveNodeViewModel(node, Localizer);
            if (directoryBadgeResolver is not null)
            {
                viewModel.ApplyDirectoryBadge(directoryBadgeResolver);
            }

            Nodes.Add(viewModel);
        }
    }

    protected override void OnLanguageChanged()
    {
        _ = LoadAsync();
        base.OnLanguageChanged();
    }
}
