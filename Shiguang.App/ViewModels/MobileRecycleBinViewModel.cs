using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.App.ViewModels;

/// <summary>One row of the recycle bin: a soft-deleted entry with its original date and deletion time.</summary>
public sealed partial class RecycleBinItemViewModel : ObservableObject
{
    public RecycleBinItemViewModel(DiaryEntry entry)
    {
        EntryId = entry.Id;
        Title = string.IsNullOrWhiteSpace(entry.Title) ? "无标题" : entry.Title.Trim();
        DiaryDateText = entry.DiaryDate.ToString("yyyy-MM-dd");
        DeletedAtText = entry.DeletedAt is { } deletedAt
            ? $"删除于 {deletedAt.LocalDateTime:MM-dd HH:mm}"
            : string.Empty;
    }

    public Guid EntryId { get; }

    public string Title { get; }

    /// <summary>The date the entry belongs to （原日期）.</summary>
    public string DiaryDateText { get; }

    /// <summary>When the entry was soft-deleted, in local time.</summary>
    public string DeletedAtText { get; }

    /// <summary>Two-step guard for the destructive action: first tap arms, second tap purges.</summary>
    [ObservableProperty]
    private bool _confirmingDelete;

    public string DeleteButtonText => ConfirmingDelete ? "确认彻底删除？" : "彻底删除";

    partial void OnConfirmingDeleteChanged(bool value)
    {
        OnPropertyChanged(nameof(DeleteButtonText));
    }
}

/// <summary>
/// The mobile recycle bin: soft-deleted entries (see
/// <see cref="IDiaryRepository.ListDeletedAsync"/>) can be restored to the
/// diary or purged for good. Purging is always a two-step action (tap to
/// arm, tap again to confirm), mirroring the vault's delete flow. The
/// shell opens this page from the 我的 tab and refreshes the diary lists
/// in response to <see cref="Mutated"/>.
/// </summary>
public sealed partial class MobileRecycleBinViewModel : ViewModelBase
{
    private readonly IDiaryRepository _diaryRepository;

    [ObservableProperty]
    private bool _confirmingEmpty;

    public MobileRecycleBinViewModel(IDiaryRepository diaryRepository)
    {
        _diaryRepository = diaryRepository;
    }

    public ObservableCollection<RecycleBinItemViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    public bool IsEmpty => Items.Count == 0;

    public string EmptyButtonText => ConfirmingEmpty ? "确认清空回收站？" : "清空回收站";

    /// <summary>Raised for brief user feedback （已恢复 / 已彻底删除 …), surfaced by the shell as a toast.</summary>
    public event Action<string>? ToastRequested;

    /// <summary>Raised after a restore / purge changed the live entry set, so the shell can refresh its lists.</summary>
    public event EventHandler? Mutated;

    partial void OnConfirmingEmptyChanged(bool value)
    {
        OnPropertyChanged(nameof(EmptyButtonText));
    }

    public async Task RefreshAsync()
    {
        try
        {
            var deleted = await _diaryRepository.ListDeletedAsync();
            Items.Clear();
            foreach (var entry in deleted)
            {
                Items.Add(new RecycleBinItemViewModel(entry));
            }

            ConfirmingEmpty = false;
            OnPropertyChanged(nameof(HasItems));
            OnPropertyChanged(nameof(IsEmpty));
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("MobileRecycleBinViewModel.RefreshAsync", ex);
        }
    }

    [RelayCommand]
    private async Task RestoreAsync(RecycleBinItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        await _diaryRepository.RestoreAsync(item.EntryId);
        await RefreshAsync();
        Mutated?.Invoke(this, EventArgs.Empty);
        ToastRequested?.Invoke("已恢复");
    }

    [RelayCommand]
    private async Task DeleteAsync(RecycleBinItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (!item.ConfirmingDelete)
        {
            // Arm this row only; any other armed row (or an armed
            // empty-bin action) is reset so one stray tap can never purge.
            foreach (var other in Items)
            {
                other.ConfirmingDelete = false;
            }

            ConfirmingEmpty = false;
            item.ConfirmingDelete = true;
            return;
        }

        await _diaryRepository.DeletePermanentlyAsync(item.EntryId);
        await RefreshAsync();
        Mutated?.Invoke(this, EventArgs.Empty);
        ToastRequested?.Invoke("已彻底删除");
    }

    [RelayCommand]
    private async Task EmptyAsync()
    {
        if (Items.Count == 0)
        {
            return;
        }

        if (!ConfirmingEmpty)
        {
            foreach (var item in Items)
            {
                item.ConfirmingDelete = false;
            }

            ConfirmingEmpty = true;
            return;
        }

        foreach (var item in Items.ToList())
        {
            await _diaryRepository.DeletePermanentlyAsync(item.EntryId);
        }

        await RefreshAsync();
        Mutated?.Invoke(this, EventArgs.Empty);
        ToastRequested?.Invoke("回收站已清空");
    }
}
