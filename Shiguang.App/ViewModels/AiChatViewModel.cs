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

/// <summary>One visible directory-tool step inside a process card.</summary>
public sealed class AiProcessStepViewModel
{
    public required string Text { get; init; }
    public string Detail { get; init; } = string.Empty;
    public bool HasDetail => Detail.Length > 0;
}

/// <summary>
/// One directory write awaiting the user's preview-confirm.
/// Inert until confirmed: nothing is stored while pending or
/// after cancel; confirm executes through AiActionService.
/// </summary>
public sealed partial class AiWritePreviewCardViewModel : ObservableObject
{
    public required DirectoryWritePreview Preview { get; init; }
    public required string IdempotencyKey { get; init; }
    public string TargetPath => Preview.TargetPath;
    public string Title => Preview.Title;
    public string TitleText { get; init; } = string.Empty;
    public string BodyText => Preview.ContentMarkdown;
    public bool IsAppend => Preview.IsAppend;
    public bool IsUpdate => Preview.IsUpdate;
    public bool IsDelete => Preview.IsDelete;
    public bool HasBody => !Preview.IsDelete;
    public string PreviewTitleKey => Preview.IsDelete
        ? "Ai.DeletePreviewTitle"
        : Preview.IsUpdate
            ? "Ai.UpdatePreviewTitle"
            : Preview.IsAppend
                ? "Ai.AppendPreviewTitle"
                : "Ai.WritePreviewTitle";
    public string CharsText { get; init; } = string.Empty;
    public string PreviewTitleText { get; init; } = string.Empty;
    public bool HasChars => CharsText.Length > 0;

    [ObservableProperty]
    private string _state = "pending"; // pending/applied/cancelled/failed

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _providerNameText = string.Empty;

    public Guid? EntryId { get; set; }
    public bool IsPending => State == "pending";
    public bool IsApplied => State == "applied";
    public bool ShowStatus => !IsPending && StatusText.Length > 0;

    partial void OnStateChanged(string value)
    {
        OnPropertyChanged(nameof(IsPending));
        OnPropertyChanged(nameof(IsApplied));
        OnPropertyChanged(nameof(ShowStatus));
    }

    partial void OnStatusTextChanged(string value) =>
        OnPropertyChanged(nameof(ShowStatus));
}

/// <summary>One chat bubble; assistant bubbles may carry sources, process steps, a write card.</summary>
public sealed partial class AiChatMessageViewModel : ObservableObject
{
    public required bool IsUser { get; init; }
    public required string Text { get; init; }
    public IReadOnlyList<AiSource> Sources { get; init; } = [];
    public bool HasSources => Sources.Count > 0;
    public System.Collections.ObjectModel.ObservableCollection<AiProcessStepViewModel>
        ProcessSteps { get; init; } = [];
    public bool HasProcessSteps => ProcessSteps.Count > 0;
    public string FooterText { get; init; } = string.Empty;
    public bool HasFooter => FooterText.Length > 0;
    public AiWritePreviewCardViewModel? WriteCard { get; init; }
    public bool HasWriteCard => WriteCard is not null;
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
    private readonly BuiltinDirectoryTools? _directoryTools;
    private readonly BuiltinAccountingTools _accountingTools;
    private int _roundTransactions;
    private readonly AiToolRegistry _tools = AiToolRegistry.CreateDefault();
    private CancellationTokenSource? _sendCts;
    private AiSendPreview? _pendingPreview;
    private string _pendingQuestion = string.Empty;
    private bool _pendingIsOrganize;
    private IReadOnlyList<AiOrganizeCandidate> _pendingCandidates = [];
    // Multi-turn conversation sent to the model (system + user +
    // assistant + approved tool results). Cleared on lock.
    private readonly List<AiChatMessageDto> _conversation = [];
    private List<AiChatMessageDto>? _pendingToolMessages;
    private readonly Dictionary<string, string> _pendingToolResults = [];
    private readonly Queue<(AiWritePreviewCardViewModel Card, AiToolCallDto Call)>
        _pendingWrites = new();
    private bool _directoryAvailable;
    private int _roundWholeReads;
    private AiCredentials? _pendingCredentials;
    private int _toolRounds;
    private readonly List<AiSource> _roundSources = [];
    private readonly List<string> _roundTools = [];
    private AiPrivacyLevel _roundLevel;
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
        IAiChatClient? client = null,
        BuiltinDirectoryTools? directoryTools = null)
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
        _directoryTools = directoryTools;
        _accountingTools = new BuiltinAccountingTools(accounting);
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
    private string _providerNameText = string.Empty;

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
            ProviderNameText = credentials.ProviderDisplayName;
            BaseUrl = credentials.BaseUrl;
            Model = credentials.Model;
            ApiKey = string.Empty; // never echo the saved key back into the form
        }
        else
        {
            IsConfigured = false;
            HasSavedKey = false;
        }

        await RefreshDirectoryAvailabilityAsync();
        NotifyCanUse();
    }

    private async Task RefreshDirectoryAvailabilityAsync()
    {
        if (_directoryTools is null || IsLocked)
        {
            _directoryAvailable = false;
            return;
        }

        var credentials = await LoadCredentialsAsync();
        _directoryAvailable = credentials is not null
            && await _directoryTools.IsAvailableAsync(
                credentials.ProviderDisplayName);
    }

    /// <summary>Lock cleanup: messages, suggestions, preview and any typed key leave memory.</summary>
    public void ClearForLock()
    {
        CancelSend();
        IsLocked = true;
        Messages.Clear();
        _conversation.Clear();
        _pendingToolMessages = null;
        _pendingToolResults.Clear();
        while (_pendingWrites.Count > 0)
        {
            _pendingWrites.Dequeue().Card.State = "cancelled";
        }

        _pendingCredentials = null;
        _directoryAvailable = false;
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
        if (_pendingWrites.Count > 0)
        {
            _ = CancelWriteAsync(_pendingWrites.Peek().Card);
            return true;
        }

        if (IsPreviewVisible)
        {
            CancelPreview();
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
        if (question.Length == 0 || IsBusy || !CanUseAi
            || IsPreviewVisible || _pendingWrites.Count > 0)
        {
            return;
        }

        var credentials = await LoadCredentialsAsync();
        if (credentials is null)
        {
            StatusText = Localizer.GetString("Ai.ChannelIncomplete");
            return;
        }

        // Only the question (plus conversation history and tool
        // definitions) leaves the device. The model decides
        // whether it needs diary/accounting tools; general
        // questions are answered directly with no personal data.
        await RefreshDirectoryAvailabilityAsync();
        Messages.Add(new AiChatMessageViewModel { IsUser = true, Text = question });
        Question = string.Empty;
        if (_conversation.Count == 0)
        {
            _conversation.Add(new AiChatMessageDto
            {
                Role = "system",
                Content = Localizer.GetString("Ai.SystemPrompt"),
            });
        }

        if (_directoryAvailable
            && _conversation.All(m => m.Content != AiTools.DirectorySystemGuidance))
        {
            _conversation.Add(new AiChatMessageDto
            {
                Role = "system",
                Content = AiTools.DirectorySystemGuidance,
            });
        }

        _conversation.Add(new AiChatMessageDto
        {
            Role = "user",
            Content = question,
        });
        _toolRounds = 0;
        _roundSources.Clear();
        _roundTools.Clear();
        _roundWholeReads = 0;
        _roundTransactions = 0;
        _roundLevel = AiPrivacyLevel.L0Aggregate;
        await ChatRoundAsync(credentials);
    }

    private async Task ChatRoundAsync(AiCredentials credentials)
    {
        IsBusy = true;
        StatusText = Localizer.GetString("Ai.Sending");
        var sendCts = new CancellationTokenSource();
        _sendCts = sendCts;
        var outcome = "ok";
        var awaitingApproval = false;
        var continuing = false;
        try
        {
            var result = await _client.CompleteWithToolsAsync(
                credentials,
                _conversation,
                AiTools.DefinitionsFor(PrivacyLevel, _directoryAvailable),
                sendCts.Token);
            if (result.ToolCalls.Count > 0 && _toolRounds < 3)
            {
                // Directory reads execute under the grant and show
                // a process card (no modal); directory writes stop
                // at a preview-confirm card; legacy L0-L2 tools keep
                // the exact-payload preview gate.
                awaitingApproval = await HandleToolCallsAsync(
                    result.ToolCalls, credentials);
                if (awaitingApproval)
                {
                    return;
                }

                // All calls were directory reads: results are in
                // the conversation, let the model continue now.
                continuing = true;
                await ChatRoundAsync(credentials);
                return;
            }

            var answer = result.Content?.Trim() ?? string.Empty;
            _conversation.Add(new AiChatMessageDto
            {
                Role = "assistant",
                Content = answer,
            });
            Messages.Add(new AiChatMessageViewModel
            {
                IsUser = false,
                Text = answer,
                FooterText = _roundWholeReads > 0
                    ? Localizer.GetFormatString(
                        "Ai.ReadFooter", _roundWholeReads,
                        credentials.ProviderDisplayName)
                    : string.Empty,
                Sources = _roundSources
                    .GroupBy(src => src.EntryId)
                    .Select(g => g.First())
                    .Take(20)
                    .ToList(),
            });
            StatusText = string.Empty;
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
            if (_sendCts == sendCts)
            {
                _sendCts = null;
            }

            sendCts.Dispose();
            if (!awaitingApproval && !continuing)
            {
                await _audit.AppendAsync(new AiAuditEntryDto
                {
                    At = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                    Level = _roundTools.Count == 0
                        ? "none"
                        : _roundWholeReads > 0
                            ? "directory"
                            : _roundLevel.ToString(),
                    Feature = "chat",
                    Tools = _roundTools.ToList(),
                    Entries = _roundSources.Count,
                    Snippets = 0,
                    Transactions = _roundTransactions,
                    ProviderHost = credentials.ProviderHost,
                    Outcome = outcome,
                });
            }
        }
    }

    /// <summary>
    /// Dispatches one round of tool calls. Directory reads run
    /// under the grant with a visible process card and no modal;
    /// directory writes stop at preview-confirm cards (nothing
    /// stored before confirm, cancel stores nothing); legacy
    /// L0-L2 tools keep the exact-payload preview gate. Returns
    /// true while waiting on the user.
    /// </summary>
    private async Task<bool> HandleToolCallsAsync(
        IReadOnlyList<AiToolCallDto> toolCalls, AiCredentials credentials)
    {
        _pendingCredentials = credentials;
        _pendingToolResults.Clear();
        _pendingWrites.Clear();
        _pendingToolMessages =
        [
            new AiChatMessageDto
            {
                Role = "assistant",
                Content = null,
                ToolCalls = toolCalls.ToList(),
            },
        ];
        _roundTools.AddRange(toolCalls.Select(c => c.Function!.Name));
        var steps = new List<AiProcessStepViewModel>();
        var legacyCalls = new List<AiToolCallDto>();
        foreach (var call in toolCalls)
        {
            var name = call.Function!.Name;
            if (name == AiTools.AccountingAdd)
            {
                // 记账直入 (user ruling): post immediately, no
                // confirm card; receipt message in chat.
                var (receipt, errorText) = await _accountingTools
                    .AddAsync(call.Function.Arguments);
                if (receipt is null)
                {
                    _pendingToolResults[call.Id] = errorText
                        ?? "[工具结果] VALIDATION_ERROR：记账失败。";
                    steps.Add(StepView(new DirectoryToolStep(
                        "denied", name, "VALIDATION_ERROR")));
                    continue;
                }

                _roundTransactions++;
                var receiptText = Localizer.GetFormatString(
                    "Ai.AccountingReceipt",
                    Localizer.GetString(receipt.IsIncome
                        ? "Ai.AccountingIncome"
                        : "Ai.AccountingExpense"),
                    AccountingAmount.Format(receipt.AmountMinor),
                    receipt.CategoryName,
                    receipt.AccountName);
                Messages.Add(new AiChatMessageViewModel
                {
                    IsUser = false,
                    Text = receiptText,
                });
                _pendingToolResults[call.Id] =
                    $"[工具结果] {receiptText}，日期 {receipt.OccurredOn}"
                    + (receipt.Note.Length > 0 ? $"，备注 {receipt.Note}" : string.Empty)
                    + "。已直接入账。";
                continue;
            }

            if (!AiTools.IsDirectoryTool(name))
            {
                legacyCalls.Add(call);
                continue;
            }

            if (_directoryTools is null || !_directoryAvailable)
            {
                _pendingToolResults[call.Id] =
                    "[工具结果] PERMISSION_DENIED：时光AI未获目录授权。";
                steps.Add(StepView(new DirectoryToolStep(
                    "denied", name, "PERMISSION_DENIED")));
                continue;
            }

            var args = AiTools.ParseDirectoryArguments(call.Function.Arguments);
            if (AiTools.IsDirectoryWriteTool(name))
            {
                var (preview, errorText) = await _directoryTools
                    .PrepareWriteAsync(name, args);
                if (preview is null)
                {
                    _pendingToolResults[call.Id] = errorText
                        ?? "[工具结果] NOT_FOUND：目录不存在或未授权。";
                    steps.Add(StepView(new DirectoryToolStep(
                        "denied", name, "NOT_FOUND")));
                    continue;
                }

                var card = new AiWritePreviewCardViewModel
                {
                    Preview = preview,
                    TitleText = preview.IsAppend
                        ? Localizer.GetFormatString("Ai.AppendTarget", preview.Title)
                        : preview.Title,
                    CharsText = preview.IsUpdate
                        ? Localizer.GetFormatString(
                            "Ai.UpdateChars", preview.OldChars, preview.NewChars)
                        : preview.IsDelete
                            ? Localizer.GetString("Ai.DeleteWarning")
                            : string.Empty,
                    PreviewTitleText = Localizer.GetString(
                        preview.IsDelete
                            ? "Ai.DeletePreviewTitle"
                            : preview.IsUpdate
                                ? "Ai.UpdatePreviewTitle"
                                : preview.IsAppend
                                    ? "Ai.AppendPreviewTitle"
                                    : "Ai.WritePreviewTitle"),
                    IdempotencyKey = Guid.NewGuid().ToString("N"),
                };
                _pendingWrites.Enqueue((card, call));
                Messages.Add(new AiChatMessageViewModel
                {
                    IsUser = false,
                    Text = Localizer.GetString("Ai.WriteIntro"),
                    WriteCard = card,
                });
                continue;
            }

            var outcome = await _directoryTools.ExecuteReadAsync(name, args);
            _pendingToolResults[call.Id] = outcome.Text;
            steps.AddRange(outcome.Steps.Select(StepView));
            _roundSources.AddRange(outcome.Sources);
            _roundWholeReads += outcome.WholeEntriesRead;
        }

        if (steps.Count > 0)
        {
            // Consecutive tool rounds share one process card
            // (search -> read), as in the mockup.
            if (Messages.LastOrDefault() is { HasProcessSteps: true } last)
            {
                foreach (var step in steps)
                {
                    last.ProcessSteps.Add(step);
                }
            }
            else
            {
                Messages.Add(new AiChatMessageViewModel
                {
                    IsUser = false,
                    Text = string.Empty,
                    ProcessSteps = new(steps),
                });
            }
        }

        if (legacyCalls.Count > 0)
        {
            var preview = await BuildLegacyPreviewAsync(legacyCalls);
            _pendingPreview = preview;
            _pendingIsOrganize = false;
            ShowPreview(preview);
            return true;
        }

        if (_pendingWrites.Count > 0)
        {
            StatusText = string.Empty;
            return true;
        }

        AppendToolResults();
        return false;
    }

    private AiProcessStepViewModel StepView(DirectoryToolStep step) => step.Kind switch
    {
        "list" => new AiProcessStepViewModel
        {
            Text = Localizer.GetString("Ai.ProcessList"),
            Detail = Localizer.GetFormatString(
                "Ai.ProcessListCount", int.TryParse(step.Detail, out var n) ? n : 0),
        },
        "search" => new AiProcessStepViewModel
        {
            Text = step.Subject.Length > 0
                ? Localizer.GetFormatString("Ai.ProcessSearch", step.Subject)
                : Localizer.GetString("Ai.ProcessSearchAll"),
            Detail = Localizer.GetFormatString(
                "Ai.ProcessSearchHits", int.TryParse(step.Detail, out var h) ? h : 0),
        },
        "read" => new AiProcessStepViewModel
        {
            Text = Localizer.GetFormatString("Ai.ProcessRead", step.Subject),
            Detail = Localizer.GetFormatString(
                "Ai.ProcessReadGrant",
                step.Detail.Split('|') is [var root, var level, ..]
                    ? $"「{root}」{level}"
                    : step.Detail),
        },
        _ => new AiProcessStepViewModel
        {
            Text = Localizer.GetFormatString("Ai.ProcessDenied", step.Detail),
        },
    };

    /// <summary>Appends assistant tool calls + results, in call order.</summary>
    private void AppendToolResults()
    {
        if (_pendingToolMessages is not { Count: > 0 } messages)
        {
            return;
        }

        _conversation.Add(messages[0]);
        foreach (var call in messages[0].ToolCalls ?? [])
        {
            _conversation.Add(new AiChatMessageDto
            {
                Role = "tool",
                ToolCallId = call.Id,
                Content = _pendingToolResults.GetValueOrDefault(
                    call.Id, "[工具结果] 已取消，未执行。"),
            });
        }

        _pendingToolMessages = null;
        _pendingToolResults.Clear();
        _pendingCredentials = null;
        _toolRounds++;
    }

    private async Task FinishToolRoundAsync()
    {
        var credentials = _pendingCredentials;
        AppendToolResults();
        if (credentials is not null)
        {
            await ChatRoundAsync(credentials);
        }
    }

    [RelayCommand]
    private async Task ConfirmWriteAsync(AiWritePreviewCardViewModel? card)
    {
        if (card is null || !card.IsPending || _pendingWrites.Count == 0
            || _pendingWrites.Peek().Card != card || _directoryTools is null)
        {
            return;
        }

        var (_, call) = _pendingWrites.Dequeue();
        IsBusy = true;
        try
        {
            var (ok, entryId, text) = await _directoryTools.ExecuteWriteAsync(
                card.Preview, card.IdempotencyKey);
            card.EntryId = entryId;
            card.State = ok ? "applied" : "failed";
            card.StatusText = ok
                ? Localizer.GetFormatString(
                    card.IsDelete
                        ? "Ai.DeleteApplied"
                        : card.IsUpdate
                            ? "Ai.UpdateApplied"
                            : card.IsAppend
                                ? "Ai.AppendApplied"
                                : "Ai.WriteApplied",
                    card.TargetPath)
                : Localizer.GetString("Ai.WriteFailed");
            _pendingToolResults[call.Id] = text;
        }
        finally
        {
            IsBusy = false;
        }

        if (_pendingWrites.Count == 0)
        {
            await FinishToolRoundAsync();
        }
    }

    [RelayCommand]
    private async Task CancelWriteAsync(AiWritePreviewCardViewModel? card)
    {
        if (card is null || !card.IsPending || _pendingWrites.Count == 0
            || _pendingWrites.Peek().Card != card)
        {
            return;
        }

        var (_, call) = _pendingWrites.Dequeue();
        card.State = "cancelled";
        card.StatusText = Localizer.GetString("Ai.WriteCancelled");
        _pendingToolResults[call.Id] =
            "[工具结果] 用户取消了写入，未落库。不要重试同一写入，除非用户再次明确要求。";
        if (_pendingWrites.Count == 0)
        {
            await FinishToolRoundAsync();
        }
    }

    [RelayCommand]
    private void OpenWriteEntry(AiWritePreviewCardViewModel? card)
    {
        if (card?.EntryId is { } entryId)
        {
            EntryOpenRequested?.Invoke(this, entryId);
        }
    }

    private async Task<AiSendPreview> BuildLegacyPreviewAsync(
        IReadOnlyList<AiToolCallDto> toolCalls)
    {
        var entries = await _diary.ListDiaryEntriesAsync();
        var snapshot = await _accounting.LoadAsync();
        var diaryCategories = (await _diaryCategories.ListAsync())
            .ToDictionary(c => c.Id, c => c.Name);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var allowed = AiTools.DefinitionsFor(PrivacyLevel)
            .Select(d => d.Function.Name)
            .ToHashSet(StringComparer.Ordinal);

        var text = new System.Text.StringBuilder();
        text.AppendLine("[AI 请求调用工具]");
        var sources = new List<AiSource>();
        var level = AiPrivacyLevel.L0Aggregate;
        var diaryCount = 0;
        var snippetCount = 0;
        var txCount = 0;
        foreach (var call in toolCalls)
        {
            var name = call.Function!.Name;
            var (year, query) = AiTools.ParseArguments(call.Function.Arguments);
            text.AppendLine($"- {name}({call.Function.Arguments})");
            AiToolResult result;
            if (!allowed.Contains(name))
            {
                // Above the user's privacy ceiling (or unknown):
                // never executed; the model is told so.
                result = new AiToolResult(name, AiPrivacyLevel.L0Aggregate,
                    $"[工具 {name} 未获用户隐私档位允许，未执行]",
                    [], 0, 0, 0);
            }
            else
            {
                var hits = name == "search_diary"
                    ? await SearchSnippetsAsync(query ?? string.Empty)
                    : [];
                result = _contextBuilder.ExecuteTool(
                    name,
                    Math.Clamp(year ?? today.Year, 2000, 2100),
                    today,
                    entries,
                    snapshot,
                    hits,
                    id => snapshot.Find(id) is { } record
                        ? AccountingViewModel.NameOfRecord(Localizer, record)
                        : "?",
                    diaryCategories);
            }

            level = (AiPrivacyLevel)Math.Max((int)level, (int)result.Level);
            diaryCount += result.DiaryEntryCount;
            snippetCount += result.SnippetCount;
            txCount += result.TransactionCount;
            sources.AddRange(result.Sources);
            text.AppendLine();
            text.AppendLine(result.Text);
            _pendingToolResults[call.Id] = result.Text;
        }

        _roundSources.AddRange(sources);
        _roundLevel = (AiPrivacyLevel)Math.Max((int)_roundLevel, (int)level);
        return new AiSendPreview(
            level,
            text.ToString().TrimEnd(),
            sources,
            toolCalls.Select(c => c.Function!.Name).ToList(),
            diaryCount,
            snippetCount,
            txCount);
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

    /// <summary>Search keywords from the model's query: whole, then longest tokens.</summary>
    internal static IReadOnlyList<string> KeywordCandidates(string question)
    {
        var cleaned = question.Trim().TrimEnd('？', '?', '。', '！', '!');
        if (cleaned.Length == 0)
        {
            return [];
        }

        var candidates = new List<string> { cleaned };
        candidates.AddRange(cleaned
            .Split([' ', '，', ',', '、', '的', '了', '吗', '呢'],
                StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.Length >= 2)
            .OrderByDescending(token => token.Length)
            .Take(3));
        return candidates.Distinct(StringComparer.Ordinal).ToList();
    }

    // ---- organize ---------------------------------------------------------

    [RelayCommand]
    private async Task OrganizeAsync()
    {
        if (IsBusy || !CanUseAi)
        {
            return;
        }

        var entries = await _diary.ListDiaryEntriesAsync();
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
        var candidates = _pendingCandidates;
        if (isOrganize)
        {
            DismissPreview();
            await SendOrganizeAsync(preview, candidates);
        }
        else if (_pendingWrites.Count > 0)
        {
            // Legacy results approved; directory writes still need
            // their own preview-confirm before anything is stored
            // or sent back to the model.
            IsPreviewVisible = false;
            PreviewText = string.Empty;
            PreviewMetaText = string.Empty;
            _pendingPreview = null;
            StatusText = string.Empty;
        }
        else
        {
            DismissPreview(keepToolState: true);
            await FinishToolRoundAsync();
        }
    }

    [RelayCommand]
    private void CancelPreview()
    {
        while (_pendingWrites.Count > 0)
        {
            var (card, _) = _pendingWrites.Dequeue();
            card.State = "cancelled";
            card.StatusText = Localizer.GetString("Ai.WriteCancelled");
        }

        if (_pendingToolMessages is not null)
        {
            // Tool results discarded, never sent. Keep the
            // conversation coherent for the next turn.
            var note = Localizer.GetString("Ai.ToolCancelled");
            _conversation.Add(new AiChatMessageDto
            {
                Role = "assistant",
                Content = note,
            });
            Messages.Add(new AiChatMessageViewModel
            {
                IsUser = false,
                Text = note,
            });
            StatusText = Localizer.GetString("Ai.Cancelled");
        }

        DismissPreview();
    }

    private void DismissPreview(bool keepToolState = false)
    {
        IsPreviewVisible = false;
        PreviewText = string.Empty;
        PreviewMetaText = string.Empty;
        _pendingPreview = null;
        _pendingQuestion = string.Empty;
        _pendingCandidates = [];
        if (!keepToolState)
        {
            _pendingToolMessages = null;
            _pendingToolResults.Clear();
            _pendingCredentials = null;
        }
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
        var sendCts = new CancellationTokenSource();
        _sendCts = sendCts;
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
