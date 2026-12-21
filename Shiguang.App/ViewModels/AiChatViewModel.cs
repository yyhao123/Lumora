using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FuX.Core.Aot.Localization;
using Shiguang.App.Localization;
using Shiguang.Core.Accounting;
using Shiguang.Core.Ai;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;

namespace Shiguang.App.ViewModels;

/// <summary>One chat bubble; assistant bubbles may carry tappable sources.</summary>
public sealed class AiChatMessageViewModel
{
    public required bool IsUser { get; init; }
    public required string Text { get; init; }
    public IReadOnlyList<AiSource> Sources { get; init; } = [];
    public bool HasSources => Sources.Count > 0;
}

/// <summary>One organize approval card: inert until the user approves or rejects it.</summary>
public sealed partial class AiSuggestionCardViewModel : ObservableObject
{
    public required AiOrganizeSuggestion Suggestion { get; init; }
    public string DateText => Suggestion.Date.ToString("yyyy-MM-dd");
    public string Title => Suggestion.Title;
    public string TagsText => Suggestion.Tags.Count == 0
        ? string.Empty
        : string.Join("  ", Suggestion.Tags.Select(t => "#" + t));
    public bool HasTags => Suggestion.Tags.Count > 0;
    public string CategoryText => Suggestion.Category ?? string.Empty;
    public bool HasCategory => Suggestion.Category is not null;
    public string SummaryText => Suggestion.Summary ?? string.Empty;
    public bool HasSummary => Suggestion.Summary is not null;

    [ObservableProperty]
    private bool _isApplied;

    [ObservableProperty]
    private bool _isRejected;

    public bool IsPending => !IsApplied && !IsRejected;

    partial void OnIsAppliedChanged(bool value) =>
        OnPropertyChanged(nameof(IsPending));

    partial void OnIsRejectedChanged(bool value) =>
        OnPropertyChanged(nameof(IsPending));
}

/// <summary>
/// AI 聊天问答 + 整理日记 (BYOK). One page, three segments: chat,
/// organize, channel settings. The API key is entered once into
/// platform custody and shared by both features (dsh-go channel
/// shape); the feature is off by default and the entry explains the
/// data flow before anything is enabled. Local tools compute every
/// amount/count on-device; the model only narrates. The password
/// vault is never registered as a tool and never sent. L2 sends
/// (snippets, including organize) always show the exact payload and
/// wait for an explicit confirmation. Locked book = unavailable and
/// all in-memory content cleared.
/// </summary>
public sealed partial class AiChatViewModel : LocalizedViewModelBase
{
    private readonly IAiCredentialCustodyService _custody;
    private readonly ISettingsService _settings;
    private readonly IDiaryRepository _diary;
    private readonly IDiarySearchService _search;
    private readonly IDiaryCategoryRepository _diaryCategories;
    private readonly AccountingService _accounting;
    private readonly IAiChatClient _client;
    private readonly IAiAuditLog _audit;
    private readonly AiContextBuilder _contextBuilder = new();
    private readonly AiOrganizeService _organize;
    private readonly AiToolRegistry _tools = AiToolRegistry.CreateDefault();
    private CancellationTokenSource? _sendCts;
    private AiSendPreview? _pendingPreview;
    private string _pendingQuestion = string.Empty;
    private bool _pendingIsOrganize;
    private IReadOnlyList<AiOrganizeCandidate> _pendingCandidates = [];
    private bool _loadingSettings;

    public AiChatViewModel(
        IAiCredentialCustodyService custody,
        ISettingsService settings,
        IDiaryRepository diary,
        IDiaryTagRepository tags,
        IDiaryCategoryRepository diaryCategories,
        IDiarySearchService search,
        AccountingService accounting,
        IAiAuditLog audit,
        IFuXLocalizer? localizer = null,
        IAiChatClient? client = null)
        : base(localizer ?? LocalizationService.Instance)
    {
        _custody = custody ?? throw new ArgumentNullException(nameof(custody));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _diary = diary ?? throw new ArgumentNullException(nameof(diary));
        _diaryCategories = diaryCategories
            ?? throw new ArgumentNullException(nameof(diaryCategories));
        _search = search ?? throw new ArgumentNullException(nameof(search));
        _accounting = accounting ?? throw new ArgumentNullException(nameof(accounting));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _client = client ?? new OpenAiCompatibleChatClient();
        _organize = new AiOrganizeService(diary, tags, diaryCategories);
        _tags = tags;
    }

    private readonly IDiaryTagRepository _tags;

    public event EventHandler? CloseRequested;

    /// <summary>A source row was tapped; the shell opens that entry.</summary>
    public event EventHandler<Guid>? EntryOpenRequested;

    /// <summary>Exposed for the vault-isolation assertion: no vault tool may ever appear here.</summary>
    public IReadOnlyCollection<AiToolDescriptor> RegisteredTools => _tools.Tools;

    public ObservableCollection<AiChatMessageViewModel> Messages { get; } = [];
    public ObservableCollection<AiSuggestionCardViewModel> Suggestions { get; } = [];

    // ---- page state -------------------------------------------------

    [ObservableProperty]
    private int _selectedTab; // 0 chat, 1 organize, 2 settings

    public bool IsChatTab => SelectedTab == 0;
    public bool IsOrganizeTab => SelectedTab == 1;
    public bool IsSettingsTab => SelectedTab == 2;

    partial void OnSelectedTabChanged(int value)
    {
        OnPropertyChanged(nameof(IsChatTab));
        OnPropertyChanged(nameof(IsOrganizeTab));
        OnPropertyChanged(nameof(IsSettingsTab));
    }

    [ObservableProperty]
    private bool _isLocked = true;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    private bool _isConfigured;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _question = string.Empty;

    public bool CustodySupported => _custody.IsSupported;

    /// <summary>Chat/organize can run: unlocked, enabled, channel saved.</summary>
    public bool CanUseAi => !IsLocked && IsEnabled && IsConfigured && CustodySupported;

    public bool ShowSetupHint => !IsLocked && !CanUseAi;

    partial void OnIsLockedChanged(bool value) => NotifyCanUse();
    partial void OnIsEnabledChanged(bool value) => NotifyCanUse();
    partial void OnIsConfiguredChanged(bool value) => NotifyCanUse();

    private void NotifyCanUse()
    {
        OnPropertyChanged(nameof(CanUseAi));
        OnPropertyChanged(nameof(ShowSetupHint));
    }

    // ---- channel settings -------------------------------------------

    [ObservableProperty]
    private string _baseUrl = string.Empty;

    [ObservableProperty]
    private string _model = string.Empty;

    [ObservableProperty]
    private string _apiKey = string.Empty;

    [ObservableProperty]
    private bool _showApiKey;

    [ObservableProperty]
    private bool _hasSavedKey;

    /// <summary>0=L0, 1=L1, 2=L2. L3 is shown as forbidden, never selectable.</summary>
    [ObservableProperty]
    private int _privacyLevelIndex;

    public AiPrivacyLevel PrivacyLevel => PrivacyLevelIndex switch
    {
        1 => AiPrivacyLevel.L1Titles,
        2 => AiPrivacyLevel.L2Snippets,
        _ => AiPrivacyLevel.L0Aggregate,
    };

    public bool IsLevelL0 => PrivacyLevelIndex == 0;
    public bool IsLevelL1 => PrivacyLevelIndex == 1;
    public bool IsLevelL2 => PrivacyLevelIndex == 2;

    partial void OnPrivacyLevelIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsLevelL0));
        OnPropertyChanged(nameof(IsLevelL1));
        OnPropertyChanged(nameof(IsLevelL2));
        if (!_loadingSettings)
        {
            _ = _settings.SetAsync(
                SettingKeys.AiPrivacyLevel, value switch
                {
                    1 => "L1",
                    2 => "L2",
                    _ => "L0",
                });
        }
    }

    // ---- send preview (L2 gate) --------------------------------------

    [ObservableProperty]
    private bool _isPreviewVisible;

    [ObservableProperty]
    private string _previewText = string.Empty;

    [ObservableProperty]
    private string _previewMetaText = string.Empty;

    // ---- lifecycle ----------------------------------------------------

    /// <summary>Loads switch/tier/channel presence; locked = cleared and unavailable.</summary>
    public async Task PrepareAsync()
    {
        if (!_accounting.IsUnlocked)
        {
            ClearForLock();
            return;
        }

        IsLocked = false;
        _loadingSettings = true;
        try
        {
            IsEnabled = await _settings.GetAsync(SettingKeys.AiEnabled, false);
            var level = await _settings.GetAsync(SettingKeys.AiPrivacyLevel, "L0");
            PrivacyLevelIndex = level switch { "L1" => 1, "L2" => 2, _ => 0 };
        }
        finally
        {
            _loadingSettings = false;
        }

        var stored = await _custody.TryRetrieveAsync();
        if (stored.Outcome == AiCredentialRetrieveOutcome.Retrieved
            && stored.Credentials is { } credentials)
        {
            IsConfigured = true;
            HasSavedKey = true;
            BaseUrl = credentials.BaseUrl;
            Model = credentials.Model;
            ApiKey = string.Empty; // never echo the saved key back into the form
        }
        else
        {
            IsConfigured = false;
            HasSavedKey = false;
        }

        NotifyCanUse();
    }

    /// <summary>Lock cleanup: messages, suggestions, preview and any typed key leave memory.</summary>
    public void ClearForLock()
    {
        CancelSend();
        IsLocked = true;
        Messages.Clear();
        Suggestions.Clear();
        Question = string.Empty;
        ApiKey = string.Empty;
        ShowApiKey = false;
        DismissPreview();
        StatusText = string.Empty;
        NotifyCanUse();
    }

    /// <summary>Mobile back-stack: preview first, then the page itself.</summary>
    public bool TryHandleBack()
    {
        if (IsPreviewVisible)
        {
            DismissPreview();
            return true;
        }

        return false;
    }

    // ---- settings commands ---------------------------------------------

    [RelayCommand]
    private async Task ToggleEnabledAsync()
    {
        if (!CustodySupported)
        {
            StatusText = Localizer.GetString("Ai.CustodyUnsupported");
            return;
        }

        IsEnabled = !IsEnabled;
        await _settings.SetAsync(SettingKeys.AiEnabled, IsEnabled);
        StatusText = Localizer.GetString(
            IsEnabled ? "Ai.EnabledHint" : "Ai.DisabledHint");
    }

    [RelayCommand]
    private void ToggleShowApiKey() => ShowApiKey = !ShowApiKey;

    [RelayCommand]
    private async Task SaveChannelAsync()
    {
        if (!CustodySupported)
        {
            StatusText = Localizer.GetString("Ai.CustodyUnsupported");
            return;
        }

        var baseUrl = BaseUrl.Trim();
        var model = Model.Trim();
        var apiKey = ApiKey.Trim();
        if (baseUrl.Length == 0 || model.Length == 0
            || (apiKey.Length == 0 && !HasSavedKey))
        {
            StatusText = Localizer.GetString("Ai.ChannelIncomplete");
            return;
        }

        try
        {
            _ = OpenAiCompatibleChatClient.ResolveEndpoint(baseUrl);
        }
        catch (AiChatException)
        {
            StatusText = Localizer.GetString("Ai.InvalidBaseUrl");
            return;
        }

        if (apiKey.Length == 0)
        {
            // Keeping the saved key: re-store with the edited URL/model.
            var stored = await _custody.TryRetrieveAsync();
            if (stored.Credentials is not { } existing)
            {
                StatusText = Localizer.GetString("Ai.ChannelIncomplete");
                return;
            }

            apiKey = existing.ApiKey;
        }

        var result = await _custody.StoreAsync(
            new AiCredentials(baseUrl, apiKey, model));
        StatusText = Localizer.GetString(result switch
        {
            AiCredentialStoreResult.Stored => "Ai.ChannelSaved",
            AiCredentialStoreResult.Unsupported => "Ai.CustodyUnsupported",
            AiCredentialStoreResult.NoSecureLockScreen => "Ai.NoSecureLockScreen",
            AiCredentialStoreResult.SoftwareKeyRefused => "Ai.SoftwareKeyRefused",
            _ => "Ai.ChannelSaveFailed",
        });
        if (result == AiCredentialStoreResult.Stored)
        {
            IsConfigured = true;
            HasSavedKey = true;
            ApiKey = string.Empty;
            ShowApiKey = false;
        }

        NotifyCanUse();
    }

    [RelayCommand]
    private async Task ClearChannelAsync()
    {
        await _custody.ClearAsync();
        IsConfigured = false;
        HasSavedKey = false;
        ApiKey = string.Empty;
        StatusText = Localizer.GetString("Ai.ChannelCleared");
        NotifyCanUse();
    }

    [RelayCommand]
    private async Task TestChannelAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var credentials = await LoadCredentialsAsync();
        if (credentials is null)
        {
            StatusText = Localizer.GetString("Ai.ChannelIncomplete");
            return;
        }

        await RunSendAsync(
            credentials,
            systemPrompt: "Reply with OK only.",
            userPrompt: "ping",
            preview: null,
            feature: "test",
            onAnswer: _ => StatusText = Localizer.GetString("Ai.TestOk"));
    }

    // ---- chat -----------------------------------------------------------

    [RelayCommand]
    private async Task AskAsync()
    {
        var question = Question.Trim();
        if (question.Length == 0 || IsBusy || !CanUseAi)
        {
            return;
        }

        var preview = await BuildChatPreviewAsync(question);
        if (preview.Level == AiPrivacyLevel.L2Snippets)
        {
            // L2: exact payload first, explicit confirmation, then send.
            _pendingPreview = preview;
            _pendingQuestion = question;
            _pendingIsOrganize = false;
            ShowPreview(preview);
            return;
        }

        await SendChatAsync(question, preview);
    }

    private async Task<AiSendPreview> BuildChatPreviewAsync(string question)
    {
        var entries = await _diary.ListAsync();
        var snapshot = await _accounting.LoadAsync();
        var hits = PrivacyLevel == AiPrivacyLevel.L2Snippets
            ? await SearchSnippetsAsync(question)
            : [];
        var diaryCategories = (await _diaryCategories.ListAsync())
            .ToDictionary(c => c.Id, c => c.Name);
        return _contextBuilder.BuildChatPreview(
            PrivacyLevel,
            DateOnly.FromDateTime(DateTime.Now),
            entries,
            snapshot,
            hits,
            id => snapshot.Find(id) is { } record
                ? AccountingViewModel.NameOfRecord(Localizer, record)
                : "?",
            diaryCategories);
    }

    private async Task<IReadOnlyList<AiSnippetHit>> SearchSnippetsAsync(string question)
    {
        var hits = new List<AiSnippetHit>();
        var seen = new HashSet<Guid>();
        foreach (var keyword in KeywordCandidates(question))
        {
            if (hits.Count >= AiContextBuilder.MaxSnippets)
            {
                break;
            }

            foreach (var result in await _search.SearchAsync(keyword))
            {
                if (result.DecryptionFailed || !seen.Add(result.EntryId))
                {
                    continue;
                }

                hits.Add(new AiSnippetHit(
                    result.EntryId, result.DiaryDate, result.Title, result.Preview));
                if (hits.Count >= AiContextBuilder.MaxSnippets)
                {
                    break;
                }
            }
        }

        return hits;
    }

    /// <summary>Local routing: the whole question first, then its longest tokens.</summary>
    internal static IReadOnlyList<string> KeywordCandidates(string question)
    {
        var cleaned = question.Trim().TrimEnd('？', '?', '。', '！', '!');
        var candidates = new List<string> { cleaned };
        candidates.AddRange(cleaned
            .Split([' ', '，', ',', '、', '的', '了', '吗', '呢'],
                StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 2)
            .OrderByDescending(token => token.Length)
            .Take(3));
        return candidates.Distinct(StringComparer.Ordinal).ToList();
    }

    private async Task SendChatAsync(string question, AiSendPreview preview)
    {
        var credentials = await LoadCredentialsAsync();
        if (credentials is null)
        {
            StatusText = Localizer.GetString("Ai.ChannelIncomplete");
            return;
        }

        Messages.Add(new AiChatMessageViewModel { IsUser = true, Text = question });
        Question = string.Empty;
        var system = Localizer.GetString("Ai.SystemPrompt");
        var user = preview.PayloadText + "\n\n[问题]\n" + question;
        await RunSendAsync(credentials, system, user, preview, "chat", answer =>
            Messages.Add(new AiChatMessageViewModel
            {
                IsUser = false,
                Text = answer,
                Sources = preview.Sources,
            }));
    }

    // ---- organize ---------------------------------------------------------

    [RelayCommand]
    private async Task OrganizeAsync()
    {
        if (IsBusy || !CanUseAi)
        {
            return;
        }

        var entries = await _diary.ListAsync();
        var tagsByEntry = await _tags.GetTagNamesByEntryAsync();
        var candidates = AiOrganizeService.PickCandidates(entries, tagsByEntry);
        if (candidates.Count == 0)
        {
            StatusText = Localizer.GetString("Ai.OrganizeEmpty");
            return;
        }

        var categories = (await _diaryCategories.ListAsync())
            .Select(c => c.Name).ToList();
        var tagNames = (await _tags.ListAsync()).Select(t => t.Name).ToList();
        var preview = AiOrganizeService.BuildPreview(candidates, categories, tagNames);
        // Organize sends snippets: always the L2 preview-confirm gate.
        _pendingPreview = preview;
        _pendingCandidates = candidates;
        _pendingIsOrganize = true;
        ShowPreview(preview);
    }

    private async Task SendOrganizeAsync(
        AiSendPreview preview, IReadOnlyList<AiOrganizeCandidate> candidates)
    {
        var credentials = await LoadCredentialsAsync();
        if (credentials is null)
        {
            StatusText = Localizer.GetString("Ai.ChannelIncomplete");
            return;
        }

        await RunSendAsync(
            credentials,
            Localizer.GetString("Ai.OrganizeSystemPrompt"),
            preview.PayloadText,
            preview,
            "organize",
            answer =>
            {
                Suggestions.Clear();
                foreach (var suggestion in AiOrganizeService.ParseSuggestions(
                             answer, candidates))
                {
                    Suggestions.Add(new AiSuggestionCardViewModel
                    {
                        Suggestion = suggestion,
                    });
                }

                StatusText = Suggestions.Count == 0
                    ? Localizer.GetString("Ai.OrganizeNoSuggestions")
                    : Localizer.GetFormatString(
                        "Ai.OrganizeReady", Suggestions.Count);
            });
    }

    [RelayCommand]
    private async Task ApproveSuggestionAsync(AiSuggestionCardViewModel? card)
    {
        if (card is null || !card.IsPending || IsLocked)
        {
            return;
        }

        var applied = await _organize.ApplyAsync(card.Suggestion);
        card.IsApplied = applied;
        StatusText = Localizer.GetString(
            applied ? "Ai.SuggestionApplied" : "Ai.SuggestionGone");
    }

    [RelayCommand]
    private void RejectSuggestion(AiSuggestionCardViewModel? card)
    {
        if (card is { IsPending: true })
        {
            card.IsRejected = true; // discarded; nothing was written
        }
    }

    // ---- preview gate / send plumbing --------------------------------------

    private void ShowPreview(AiSendPreview preview)
    {
        PreviewText = preview.PayloadText;
        PreviewMetaText = Localizer.GetFormatString(
            "Ai.PreviewMeta",
            preview.Level.ToString(),
            preview.DiaryEntryCount,
            preview.SnippetCount,
            preview.TransactionCount);
        IsPreviewVisible = true;
    }

    [RelayCommand]
    private async Task ConfirmPreviewAsync()
    {
        var preview = _pendingPreview;
        if (preview is null || IsBusy)
        {
            return;
        }

        var isOrganize = _pendingIsOrganize;
        var question = _pendingQuestion;
        var candidates = _pendingCandidates;
        DismissPreview();
        if (isOrganize)
        {
            await SendOrganizeAsync(preview, candidates);
        }
        else
        {
            await SendChatAsync(question, preview);
        }
    }

    [RelayCommand]
    private void CancelPreview() => DismissPreview();

    private void DismissPreview()
    {
        IsPreviewVisible = false;
        PreviewText = string.Empty;
        PreviewMetaText = string.Empty;
        _pendingPreview = null;
        _pendingQuestion = string.Empty;
        _pendingCandidates = [];
    }

    [RelayCommand]
    private void CancelSend() => _sendCts?.Cancel();

    private async Task<AiCredentials?> LoadCredentialsAsync()
    {
        var stored = await _custody.TryRetrieveAsync();
        return stored.Outcome == AiCredentialRetrieveOutcome.Retrieved
            ? stored.Credentials
            : null;
    }

    /// <summary>
    /// One send with busy/cancel state, honest error copy and an audit
    /// line (tier/tools/counts/host/outcome only — never content).
    /// </summary>
    private async Task RunSendAsync(
        AiCredentials credentials,
        string systemPrompt,
        string userPrompt,
        AiSendPreview? preview,
        string feature,
        Action<string> onAnswer)
    {
        IsBusy = true;
        StatusText = Localizer.GetString("Ai.Sending");
        _sendCts = new CancellationTokenSource();
        var outcome = "ok";
        try
        {
            var answer = await _client.CompleteAsync(
                credentials, systemPrompt, userPrompt, _sendCts.Token);
            onAnswer(answer);
            if (feature == "chat")
            {
                StatusText = string.Empty;
            }
        }
        catch (OperationCanceledException)
        {
            outcome = "cancelled";
            StatusText = Localizer.GetString("Ai.Cancelled");
        }
        catch (AiChatException ex)
        {
            outcome = ex.Kind.ToString();
            StatusText = Localizer.GetString(ex.Kind switch
            {
                AiChatErrorKind.Auth => "Ai.ErrorAuth",
                AiChatErrorKind.RateLimited => "Ai.ErrorRateLimited",
                AiChatErrorKind.Network => "Ai.ErrorNetwork",
                AiChatErrorKind.Timeout => "Ai.ErrorTimeout",
                AiChatErrorKind.InvalidEndpoint => "Ai.InvalidBaseUrl",
                AiChatErrorKind.EmptyResponse => "Ai.ErrorEmpty",
                _ => "Ai.ErrorProvider",
            });
        }
        finally
        {
            IsBusy = false;
            _sendCts.Dispose();
            _sendCts = null;
            await _audit.AppendAsync(new AiAuditEntryDto
            {
                At = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                Level = preview?.Level.ToString() ?? "none",
                Feature = feature,
                Tools = preview?.ToolNames.ToList() ?? [],
                Entries = preview?.DiaryEntryCount ?? 0,
                Snippets = preview?.SnippetCount ?? 0,
                Transactions = preview?.TransactionCount ?? 0,
                ProviderHost = credentials.ProviderHost,
                Outcome = outcome,
            });
        }
    }

    // ---- misc commands -------------------------------------------------------

    [RelayCommand]
    private void SetPrivacyLevel(string? level) =>
        PrivacyLevelIndex = int.TryParse(level, out var index)
            ? Math.Clamp(index, 0, 2)
            : 0;

    [RelayCommand]
    private void ShowTab(string? tab) =>
        SelectedTab = int.TryParse(tab, out var index) ? Math.Clamp(index, 0, 2) : 0;

    [RelayCommand]
    private void OpenSource(AiSource? source)
    {
        if (source is not null)
        {
            EntryOpenRequested?.Invoke(this, source.EntryId);
        }
    }

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);
}
