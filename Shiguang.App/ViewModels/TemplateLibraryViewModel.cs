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

    // Default-template cache (2026-12-24 device: 写日记 took ~2 s
    // to open — the tap awaited GetDefaultAsync, whose SQLite read
    // can queue behind a sync write lock until the 2 s timeout).
    // The cache is preloaded at construction and refreshed after
    // every library mutation / list load, so the tap path seeds
    // from memory and never waits on the store. A cache miss
    // (preload still in flight) falls back to the async-apply
    // path in the editor session, never to a blocking wait.
    private DiaryTemplate? _cachedDefault;
    private bool _defaultCacheLoaded;

    public TemplateLibraryViewModel(ITemplateService templateService, IFuXLocalizer? localizer = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _templateService = templateService;
        _ = RefreshDefaultCacheAsync();
    }

    /// <summary>
    /// The cached marked default, when the preload/refresh has
    /// landed. <c>Loaded=false</c> means "not known yet" — the
    /// caller must not block on it (open blank, apply async).
    /// </summary>
    public (bool Loaded, DiaryTemplate? Default) CachedDefault =>
        (_defaultCacheLoaded, _cachedDefault);

    /// <summary>Re-reads the marked default into the cache; failures keep the previous value.</summary>
    public async Task RefreshDefaultCacheAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _cachedDefault = await _templateService.GetDefaultAsync(cancellationToken);
            _defaultCacheLoaded = true;
        }
        catch
        {
            // Locked/corrupt store: the cache stays unloaded and
            // the next tap takes the async-apply path, which
            // surfaces/logs the failure there.
        }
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
        _cachedDefault = templates.FirstOrDefault(template => template.IsDefault);
        _defaultCacheLoaded = true;
        Templates.Clear();
        foreach (var template in templates)
        {
            Templates.Add(new TemplateItemViewModel(template, Localizer));
        }
    }

    /// <summary>The marked default template, if any — the direct new-entry flow seeds it without opening the picker.</summary>
    public async Task<DiaryTemplate?> GetDefaultAsync(CancellationToken cancellationToken = default)
    {
        var result = await _templateService.GetDefaultAsync(cancellationToken);
        _cachedDefault = result;
        _defaultCacheLoaded = true;
        return result;
    }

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
