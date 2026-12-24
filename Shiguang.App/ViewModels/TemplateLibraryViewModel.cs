using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Entries;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>One row of the template library (picker + manager share the list).</summary>
public sealed partial class TemplateItemViewModel : ObservableObject
{
    private readonly IFuXLocalizer _localizer;

    public TemplateItemViewModel(DiaryTemplate template, IFuXLocalizer localizer)
    {
        Template = template;
        _localizer = localizer;
    }

    public DiaryTemplate Template { get; private set; }

    public Guid Id => Template.Id;

    public bool IsBuiltIn => Template.IsBuiltIn;

    public bool IsDefault => Template.IsDefault;

    /// <summary>Built-in names come from localization (keyed by the template's stable key); user names are literal.</summary>
    public string DisplayName => Template is { IsBuiltIn: true, Key: { } key }
        ? _localizer.GetString($"Template.Name.{ToPascalCase(key)}")
        : Template.Name;

    public void Refresh(DiaryTemplate template)
    {
        Template = template;
        OnPropertyChanged(nameof(Template));
        OnPropertyChanged(nameof(IsDefault));
        OnPropertyChanged(nameof(DisplayName));
    }

    private static string ToPascalCase(string key)
    {
        var builder = new StringBuilder();
        foreach (var part in key.Split('-'))
        {
            if (part.Length == 0)
            {
                continue;
            }

            builder.Append(char.ToUpperInvariant(part[0]));
            builder.Append(part.AsSpan(1));
        }

        return builder.ToString();
    }
}

/// <summary>
/// The template library surface shared by the desktop dialog and the
/// mobile bottom sheet (Phase 2 package B): list, pick, set/clear
/// default, rename, delete, and save-entry-as-template. Picking is
/// reported through <see cref="ChosenTemplate"/> / <see cref="BlankChosen"/>
/// for the hosting surface to act on.
/// </summary>
public sealed partial class TemplateLibraryViewModel : LocalizedViewModelBase
{
    private readonly ITemplateService _templateService;

    public TemplateLibraryViewModel(ITemplateService templateService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _templateService = templateService;
    }

    public ObservableCollection<TemplateItemViewModel> Templates { get; } = [];

    /// <summary>The template picked for a new entry (null until a pick happens).</summary>
    public DiaryTemplate? ChosenTemplate { get; private set; }

    /// <summary>True when the user explicitly picked "blank" over any template.</summary>
    public bool BlankChosen { get; private set; }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        // A fresh surface must not inherit a previous dialog's pick.
        ChosenTemplate = null;
        BlankChosen = false;
        var templates = await _templateService.ListAsync(cancellationToken);
        Templates.Clear();
        foreach (var template in templates)
        {
            Templates.Add(new TemplateItemViewModel(template, Localizer));
        }
    }

    /// <summary>The marked default template, if any — the direct new-entry flow seeds it without opening the picker.</summary>
    public Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default) =>
        _templateService.GetDefaultAsync(cancellationToken);

    public void Choose(TemplateItemViewModel? item)
    {
        if (item is not null)
        {
            ChosenTemplate = item.Template;
        }
    }

    public void ChooseBlank()
    {
        BlankChosen = true;
        ChosenTemplate = null;
    }

    public async Task SetDefaultAsync(TemplateItemViewModel item)
    {
        await _templateService.SetDefaultAsync(item.Id);
        await LoadAsync();
    }

    public async Task ClearDefaultAsync()
    {
        await _templateService.SetDefaultAsync(null);
        await LoadAsync();
    }

    public async Task DeleteAsync(TemplateItemViewModel item)
    {
        await _templateService.DeleteAsync(item.Id);
        await LoadAsync();
    }

    public async Task RenameAsync(TemplateItemViewModel item, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            return;
        }

        await _templateService.UpdateAsync(item.Template with { Name = newName.Trim() });
        await LoadAsync();
    }

    /// <summary>"Save as template": capture an entry's stored-format content under a new name.</summary>
    public async Task<DiaryTemplate> SaveEntryAsTemplateAsync(string name, string entryContent)
    {
        var created = await _templateService.CreateAsync(name, entryContent);
        await LoadAsync();
        return created;
    }
}
