using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.Core.Updates;

namespace Shiguang.App.ViewModels;

/// <summary>
/// New-version prompt (approved mockup 2026-12-21): shown at most
/// once per local day after the main UI is reached. “去官网下载”
/// opens the official download page; “稍后” closes it and the next
/// day may prompt again. Release notes render only when the
/// backend supplied them — never invented here.
/// </summary>
public sealed partial class UpdatePromptViewModel : LocalizedViewModelBase
{
    public const string OfficialDownloadUrl =
        "https://shiguang.20250128.top/download";

    private readonly Func<Task> _openDownload;
    private readonly Action _close;

    public UpdatePromptViewModel(
        UpdateInfo update,
        string currentVersion,
        Func<Task> openDownload,
        Action close,
        IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        Update = update;
        CurrentVersion = currentVersion.Trim().TrimStart('v', 'V');
        _openDownload = openDownload;
        _close = close;
        NoteLines = SplitNotes(update.Notes);
    }

    public UpdateInfo Update { get; }

    public string CurrentVersion { get; }

    public string VersionText =>
        Localizer.GetFormatString(
            "UpdatePrompt.Version", Update.Version.Trim().TrimStart('v', 'V'));

    public string CurrentVersionText =>
        Localizer.GetFormatString("UpdatePrompt.CurrentVersion", CurrentVersion);

    public IReadOnlyList<string> NoteLines { get; }

    public bool HasNotes => NoteLines.Count > 0;

    [RelayCommand]
    private async Task DownloadAsync()
    {
        _close();
        await _openDownload();
    }

    [RelayCommand]
    private void Later() => _close();

    private static IReadOnlyList<string> SplitNotes(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes))
        {
            return [];
        }

        return notes
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimStart('-', '•', '·', ' ').Trim())
            .Where(line => line.Length > 0)
            .ToArray();
    }
}
