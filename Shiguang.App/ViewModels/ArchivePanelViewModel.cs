using System.Collections.ObjectModel;
using FuX.Core.Aot.Localization;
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

    public async Task LoadAsync()
    {
        var nodes = await _archiveService.GetArchiveAsync();
        Nodes.Clear();
        foreach (var node in nodes)
        {
            Nodes.Add(new ArchiveNodeViewModel(node, Localizer));
        }
    }

    protected override void OnLanguageChanged()
    {
        _ = LoadAsync();
        base.OnLanguageChanged();
    }
}
