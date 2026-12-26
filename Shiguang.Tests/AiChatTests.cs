using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Accounting;
using Shiguang.Core.Ai;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Entries;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;
using Shiguang.Infrastructure.Platform;

namespace Shiguang.Tests;

/// <summary>
/// AI 聊天问答 + 整理日记 (BYOK): privacy-tier payload construction
/// (L0 aggregates only / L1 titles / L2 snippets / L3 forbidden),
/// amounts computed locally through the analytics kernel, vault
/// isolation (never a tool), L2 preview-confirm gate, organize
/// approval writes (approve writes, reject writes nothing), locked
/// = unavailable + memory cleared, API key never in settings /
/// audit / state file plaintext, and the narrow-width layout guard.
/// </summary>
public sealed class AiChatTests
{
    private static readonly Guid Food = Guid.NewGuid();

    private static DiaryEntry Entry(string date, string title, string content = "正文内容") =>
        new()
        {
            Title = title,
            Content = content,
            DiaryDate = DateOnly.Parse(date),
            EditorMode = EntryEditorMode.Markdown,
            WordCount = content.Length,
        };

    private static AccountingSnapshot Snapshot(params AccountingRecord[] records) =>
        new() { Records = records };

    private static AccountingRecord Tx(
        AccountingTxType type, long minor, string date) => new(
        new AccountingEnvelopeDto
        {
            Id = Guid.NewGuid(),
            Kind = AccountingRecordKind.Transaction,
            VersionId = Guid.NewGuid().ToString("N"),
        },
        new AccountingPayloadDto
        {
            TxType = type,
            AmountMinor = minor,
            OccurredOn = date,
            CategoryId = Food,
            AccountId = Guid.NewGuid(),
        });

    private static AiSendPreview Build(
        AiPrivacyLevel level,
        IReadOnlyList<AiSnippetHit>? hits = null) =>
        new AiContextBuilder().BuildChatPreview(
            level,
            new DateOnly(2026, 12, 21),
            [Entry("2026-05-12", "去成都", "在成都吃了火锅，秘密片段")],
            Snapshot(
                Tx(AccountingTxType.Expense, 10000, "2026-05-12"),
                Tx(AccountingTxType.Expense, -2500, "2026-05-13")), // refund nets
            hits ?? [new AiSnippetHit(Guid.NewGuid(), new DateOnly(2026, 5, 12),
                "去成都", "在成都吃了火锅，秘密片段")],
            _ => "餐饮",
            new Dictionary<Guid, string>());

    // ---- privacy tiers ------------------------------------------------

    [Fact]
    public void L0_AggregatesOnly_NoTitlesNoSnippets_AmountsLocal()
    {
        var preview = Build(AiPrivacyLevel.L0Aggregate);
        Assert.Contains("¥75.00", preview.PayloadText); // 100 - 25 refund, local math
        Assert.Contains("餐饮", preview.PayloadText);
        Assert.DoesNotContain("去成都", preview.PayloadText);
        Assert.DoesNotContain("秘密片段", preview.PayloadText);
        Assert.Empty(preview.Sources);
        Assert.Equal(0, preview.SnippetCount);
    }

    [Fact]
    public void L1_AddsTitlesAndDates_StillNoBody()
    {
        var preview = Build(AiPrivacyLevel.L1Titles);
        Assert.Contains("2026-05-12 去成都", preview.PayloadText);
        Assert.DoesNotContain("秘密片段", preview.PayloadText);
        Assert.Single(preview.Sources);
    }

    [Fact]
    public void L2_AddsTruncatedSnippets_WithSources()
    {
        var preview = Build(AiPrivacyLevel.L2Snippets);
        Assert.Contains("秘密片段", preview.PayloadText);
        Assert.Equal(1, preview.SnippetCount);
        Assert.Contains("search_diary", preview.ToolNames);
        Assert.NotEmpty(preview.Sources);
    }

    [Fact]
    public void L2_NoFtsHits_FallsBackToRecentSnippets()
    {
        // Generic questions yield no FTS keyword; L2 preview-confirm
        // still gates the exact payload, so recent snippets fill in.
        var preview = Build(AiPrivacyLevel.L2Snippets, hits: []);
        Assert.Contains("秘密片段", preview.PayloadText);
        Assert.Contains("最近日记片段", preview.PayloadText);
        Assert.Equal(1, preview.SnippetCount);
    }

    [Fact]
    public void L3_IsForbidden_NoBuilder()
    {
        Assert.Throws<AiPrivacyLevelForbiddenException>(
            () => Build(AiPrivacyLevel.L3Raw));
    }

    // ---- vault isolation ------------------------------------------------

    [Fact]
    public void ToolRegistry_HasNoVaultTool_AndRefusesToRegisterOne()
    {
        var registry = AiToolRegistry.CreateDefault();
        Assert.All(registry.Tools, tool =>
            Assert.DoesNotContain("vault", tool.Name, StringComparison.OrdinalIgnoreCase));
        // Write tools: directory create/append/update/delete (grant
        // + preview-confirm) and accounting_add (direct post, user
        // ruling — no confirm card).
        Assert.Equal(
            ["accounting_add", "append_entry", "create_entry",
             "delete_entry", "update_entry"],
            registry.Tools.Where(t => t.IsWrite)
                .Select(t => t.Name).OrderBy(n => n).ToArray());
        Assert.Throws<InvalidOperationException>(() => registry.Register(
            new AiToolDescriptor("vault_read", AiToolSensitivity.Snippet, false)));
        Assert.Throws<InvalidOperationException>(() => registry.Register(
            new AiToolDescriptor("password_list", AiToolSensitivity.Snippet, false)));
    }

    // ---- custody ----------------------------------------------------------

    [Fact]
    public async Task UnsupportedCustody_RefusesStore_NoPlaintextFallback()
    {
        var custody = new UnsupportedAiCredentialCustodyService();
        Assert.False(custody.IsSupported);
        Assert.Equal(
            AiCredentialStoreResult.Unsupported,
            await custody.StoreAsync(
                new AiCredentials("https://api.example.com/v1", "sk-secret", "m")));
    }

    [Fact]
    public async Task WindowsCustody_RoundTrips_StateFileHasNoKeyPlaintext()
    {
        var dir = Directory.CreateDirectory(
            Path.Combine(Path.GetTempPath(), "ai-custody-" + Guid.NewGuid().ToString("N")));
        try
        {
            var path = Path.Combine(dir.FullName, "ai-credentials.v1.bin");
            // Fake DPAPI: XOR with entropy, throws on entropy mismatch.
            static byte[] Xor(byte[] data, byte[] entropy) =>
                data.Select((b, i) => (byte)(b ^ entropy[i % entropy.Length])).ToArray();
            var custody = new WindowsAiCredentialCustodyService(
                path, isWindows: true, Xor, Xor);
            Assert.Equal(
                AiCredentialStoreResult.Stored,
                await custody.StoreAsync(new AiCredentials(
                    "https://api.example.com/v1", "sk-very-secret-key", "model-x")));

            var onDisk = await File.ReadAllBytesAsync(path);
            Assert.DoesNotContain(
                "sk-very-secret-key", Encoding.UTF8.GetString(onDisk));

            var retrieved = await custody.TryRetrieveAsync();
            Assert.Equal(AiCredentialRetrieveOutcome.Retrieved, retrieved.Outcome);
            Assert.Equal("sk-very-secret-key", retrieved.Credentials!.ApiKey);
            Assert.Equal("api.example.com", retrieved.Credentials.ProviderHost);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    // ---- HTTP client --------------------------------------------------------

    private sealed class StubHandler(HttpStatusCode status, string body)
        : HttpMessageHandler
    {
        public string? LastAuthorization { get; private set; }
        public string? LastBody { get; private set; }
        public Uri? LastUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastAuthorization = request.Headers.Authorization?.ToString();
            LastUri = request.RequestUri;
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task Client_PostsToCompletions_ParsesAnswer()
    {
        var handler = new StubHandler(HttpStatusCode.OK,
            """{"choices":[{"message":{"role":"assistant","content":"今年支出 ¥75。"}}]}""");
        var client = new OpenAiCompatibleChatClient(handler);
        var answer = await client.CompleteAsync(
            new AiCredentials("https://api.example.com/v1/", "sk-abc", "m1"),
            "sys", "user");
        Assert.Equal("今年支出 ¥75。", answer);
        Assert.Equal(
            "https://api.example.com/v1/chat/completions",
            handler.LastUri!.ToString());
        Assert.Equal("Bearer sk-abc", handler.LastAuthorization);
        Assert.Contains("\"model\":\"m1\"", handler.LastBody);
    }

    [Fact]
    public async Task Client_AuthError_Mapped_AndKeyNotInMessage()
    {
        var handler = new StubHandler(HttpStatusCode.Unauthorized, "bad key sk-abc");
        var client = new OpenAiCompatibleChatClient(handler);
        var ex = await Assert.ThrowsAsync<AiChatException>(() => client.CompleteAsync(
            new AiCredentials("https://api.example.com/v1", "sk-abc", "m1"),
            "sys", "user"));
        Assert.Equal(AiChatErrorKind.Auth, ex.Kind);
        Assert.DoesNotContain("sk-abc", ex.Message);
    }

    [Fact]
    public void Client_InvalidEndpoint_Refused()
    {
        Assert.Throws<AiChatException>(
            () => OpenAiCompatibleChatClient.ResolveEndpoint("not a url"));
        Assert.Throws<AiChatException>(
            () => OpenAiCompatibleChatClient.ResolveEndpoint("ftp://x.example"));
    }

    // ---- organize parse / apply ----------------------------------------------

    [Fact]
    public void OrganizeParse_ToleratesFences_DropsUnknownAndEmpty()
    {
        var candidates = new[]
        {
            new AiOrganizeCandidate(Entry("2026-05-12", "去成都"), []),
        };
        var parsed = AiOrganizeService.ParseSuggestions(
            "好的：```json\n{\"suggestions\":["
            + "{\"index\":0,\"tags\":[\"旅行\",\"#美食\",\"旅行\"],\"category\":\"生活\",\"summary\":\"去成都吃火锅。\"},"
            + "{\"index\":9,\"tags\":[\"x\"]},{\"index\":0,\"tags\":[]} ]}\n```",
            candidates);
        var suggestion = Assert.Single(parsed);
        Assert.Equal(["旅行", "美食"], suggestion.Tags);
        Assert.Equal("生活", suggestion.Category);
        Assert.Equal("去成都吃火锅。", suggestion.Summary);
    }

    // ---- view-model -------------------------------------------------------------

    private sealed class MemoryMetaStore : IDiaryEncryptionMetaStore
    {
        public DiaryEncryptionMetaRecord? Meta { get; set; }
        public Task<DiaryEncryptionMetaRecord?> GetMetaAsync(CancellationToken ct = default) =>
            Task.FromResult(Meta);
        public Task SaveMetaAsync(DiaryEncryptionMetaRecord meta, CancellationToken ct = default)
        {
            Meta = meta;
            return Task.CompletedTask;
        }
        public Task DeleteMetaAsync(CancellationToken ct = default)
        {
            Meta = null;
            return Task.CompletedTask;
        }
    }

    private sealed class MemoryAccountingStore : IAccountingStore
    {
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(
            CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>([]);
        public Task UpsertAsync(AccountingEnvelopeDto e, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task<string?> GetKvAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
        public Task SetKvAsync(string key, string value, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class MemoryCustody : IAiCredentialCustodyService
    {
        public AiCredentials? Stored { get; set; }
        public bool IsSupported => true;
        public Action<string>? DiagnosticSink { get; set; }
        public Task<AiCredentialStoreResult> StoreAsync(
            AiCredentials credentials, CancellationToken ct = default)
        {
            Stored = credentials;
            return Task.FromResult(AiCredentialStoreResult.Stored);
        }
        public Task<AiCredentialRetrieveResult> TryRetrieveAsync(
            CancellationToken ct = default) =>
            Task.FromResult(Stored is null
                ? AiCredentialRetrieveResult.Fail(AiCredentialRetrieveOutcome.NotStored)
                : new AiCredentialRetrieveResult(
                    AiCredentialRetrieveOutcome.Retrieved, Stored));
        public Task<bool> ClearAsync(CancellationToken ct = default)
        {
            Stored = null;
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingClient(string answer) : IAiChatClient
    {
        public int Calls { get; private set; }
        public string LastUserPrompt { get; private set; } = string.Empty;
        public List<IReadOnlyList<AiChatMessageDto>> Conversations { get; } = [];
        public Queue<AiCompletionResult> Script { get; } = new();

        public Task<string> CompleteAsync(
            AiCredentials credentials, string systemPrompt, string userPrompt,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            LastUserPrompt = userPrompt;
            return Task.FromResult(answer);
        }

        public Task<AiCompletionResult> CompleteWithToolsAsync(
            AiCredentials credentials,
            IReadOnlyList<AiChatMessageDto> messages,
            IReadOnlyList<AiToolDefinitionDto> tools,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            Conversations.Add(messages.ToList());
            LastUserPrompt = string.Join("\n",
                messages.Select(m => m.Content ?? string.Empty));
            return Task.FromResult(Script.Count > 0
                ? Script.Dequeue()
                : new AiCompletionResult(answer, []));
        }

        public static AiCompletionResult ToolCall(
            string name, string arguments = "{}") => new(null,
            [new AiToolCallDto
            {
                Id = "call-1",
                Function = new AiToolFunctionCallDto
                {
                    Name = name,
                    Arguments = arguments,
                },
            }]);
    }

    private sealed class FakeSearch : IDiarySearchService
    {
        public Task<IReadOnlyList<DiarySearchResult>> SearchAsync(
            string keyword, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DiarySearchResult>>(
                keyword.Contains("成都")
                    ? [new DiarySearchResult(
                        Guid.NewGuid(), "去成都", "在成都吃了火锅，秘密片段",
                        new DateOnly(2026, 5, 12), null, DateTimeOffset.UtcNow)]
                    : []);

        public Task<IReadOnlyList<DiarySearchResult>> SearchAsync(
            DiarySearchQuery query, CancellationToken ct = default) =>
            SearchAsync(query.Keyword, ct);
    }

    private sealed record Fixture(
        AiChatViewModel Vm,
        DiaryEncryptionSession Session,
        FakeDiaryRepository Diary,
        FakeTagRepository Tags,
        FakeCategoryRepository Categories,
        FakeSettingsService Settings,
        MemoryCustody Custody,
        RecordingClient Client,
        InMemoryAiAuditLog Audit);

    private static async Task<Fixture> NewFixtureAsync(
        bool unlock = true, string answer = "今年你去了成都。")
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        if (!unlock)
        {
            session.Lock();
        }

        var diary = new FakeDiaryRepository();
        diary.Entries.Add(Entry(
            DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd"),
            "去成都", "在成都吃了火锅，秘密片段"));
        var tags = new FakeTagRepository();
        var categories = new FakeCategoryRepository();
        var settings = new FakeSettingsService();
        var custody = new MemoryCustody
        {
            Stored = new AiCredentials(
                "https://api.example.com/v1", "sk-very-secret-key", "model-x"),
        };
        var client = new RecordingClient(answer);
        var audit = new InMemoryAiAuditLog();
        var vm = new AiChatViewModel(
            custody, settings, diary, tags, categories, new FakeSearch(),
            new AccountingService(new MemoryAccountingStore(), session),
            audit, client: client);
        await settings.SetAsync(SettingKeys.AiEnabled, true);
        await vm.PrepareAsync();
        return new Fixture(
            vm, session, diary, tags, categories, settings, custody, client, audit);
    }

    [Fact]
    public async Task ViewModel_Locked_Unavailable_AndClearsMemory()
    {
        var f = await NewFixtureAsync(unlock: false);
        Assert.True(f.Vm.IsLocked);
        Assert.False(f.Vm.CanUseAi);

        var unlocked = await NewFixtureAsync();
        unlocked.Vm.Question = "今年做了什么";
        await unlocked.Vm.AskCommand.ExecuteAsync(null);
        Assert.Equal(2, unlocked.Vm.Messages.Count);
        unlocked.Session.Lock();
        unlocked.Vm.ClearForLock();
        Assert.True(unlocked.Vm.IsLocked);
        Assert.Empty(unlocked.Vm.Messages);
        Assert.Equal(string.Empty, unlocked.Vm.Question);
        Assert.False(unlocked.Vm.CanUseAi);
    }

    [Fact]
    public async Task ViewModel_L0_SendsAggregates_AuditHasNoContentOrKey()
    {
        var f = await NewFixtureAsync();
        Assert.True(f.Vm.CanUseAi);
        f.Client.Script.Enqueue(RecordingClient.ToolCall("accounting_stats"));
        f.Vm.Question = "今年花了多少钱";
        await f.Vm.AskCommand.ExecuteAsync(null);
        // First send is the question only; tool result waits for approval.
        Assert.Equal(1, f.Client.Calls);
        Assert.DoesNotContain("秘密片段", f.Client.LastUserPrompt);
        Assert.True(f.Vm.IsPreviewVisible);
        await f.Vm.ConfirmPreviewCommand.ExecuteAsync(null);
        Assert.Equal(2, f.Client.Calls);
        Assert.DoesNotContain("秘密片段", f.Client.LastUserPrompt);
        Assert.DoesNotContain("去成都", f.Client.LastUserPrompt);

        var audit = Assert.Single(f.Audit.Entries);
        Assert.Equal("L0Aggregate", audit.Level);
        Assert.Equal("api.example.com", audit.ProviderHost);
        var auditText = System.Text.Json.JsonSerializer.Serialize(
            audit, AiJsonContext.Default.AiAuditEntryDto);
        Assert.DoesNotContain("sk-very-secret-key", auditText);
        Assert.DoesNotContain("秘密片段", auditText);
        Assert.DoesNotContain("今年花了多少钱", auditText);
    }

    [Fact]
    public async Task ViewModel_L2_PreviewGate_NoSendBeforeConfirm()
    {
        var f = await NewFixtureAsync();
        f.Vm.SetPrivacyLevelCommand.Execute("2");
        f.Client.Script.Enqueue(RecordingClient.ToolCall(
            "search_diary", "{\"query\":\"成都\"}"));
        f.Vm.Question = "成都那次怎么样";
        await f.Vm.AskCommand.ExecuteAsync(null);
        // Question sent, model requested the tool, result previewed
        // locally — snippet not sent before approval.
        Assert.Equal(1, f.Client.Calls);
        Assert.DoesNotContain("秘密片段", f.Client.LastUserPrompt);
        Assert.True(f.Vm.IsPreviewVisible);
        Assert.Contains("秘密片段", f.Vm.PreviewText);

        await f.Vm.ConfirmPreviewCommand.ExecuteAsync(null);
        Assert.False(f.Vm.IsPreviewVisible);
        Assert.Equal(2, f.Client.Calls);
        Assert.Contains("秘密片段", f.Client.LastUserPrompt);
    }

    [Fact]
    public async Task ViewModel_GeneralQuestion_NoToolNoPreview_MultiTurnContext()
    {
        var f = await NewFixtureAsync(answer: "在日记本管理里开。");
        f.Vm.SetPrivacyLevelCommand.Execute("2");
        f.Vm.Question = "如何解锁";
        await f.Vm.AskCommand.ExecuteAsync(null);
        Assert.False(f.Vm.IsPreviewVisible);
        Assert.Equal(1, f.Client.Calls);
        Assert.DoesNotContain("秘密片段", f.Client.LastUserPrompt);
        Assert.DoesNotContain("去成都", f.Client.LastUserPrompt);
        Assert.Equal(2, f.Vm.Messages.Count);

        // Second turn carries the first Q&A as context.
        f.Vm.Question = "那自动锁定呢";
        await f.Vm.AskCommand.ExecuteAsync(null);
        Assert.Equal(4, f.Vm.Messages.Count);
        var second = f.Client.Conversations[1];
        Assert.Contains(second, m => m.Content == "如何解锁");
        Assert.Contains(second, m => m.Content == "在日记本管理里开。");
        Assert.Contains(second, m => m.Content == "那自动锁定呢");
        var audit = f.Audit.Entries[^1];
        Assert.Equal("none", audit.Level);
        Assert.Empty(audit.Tools);
    }

    [Fact]
    public async Task ViewModel_Organize_ApproveWrites_RejectWritesNothing()
    {
        var f = await NewFixtureAsync(answer:
            "{\"suggestions\":[{\"index\":0,\"tags\":[\"旅行\"],"
            + "\"category\":\"生活\",\"summary\":\"去成都吃火锅。\"}]}");
        await f.Vm.OrganizeCommand.ExecuteAsync(null);
        Assert.True(f.Vm.IsPreviewVisible); // organize is L2: preview first
        Assert.Equal(0, f.Client.Calls);
        await f.Vm.ConfirmPreviewCommand.ExecuteAsync(null);

        var card = Assert.Single(f.Vm.Suggestions);
        // Reject path first on a copy: rejecting writes nothing.
        var rejected = await NewFixtureAsync(answer:
            "{\"suggestions\":[{\"index\":0,\"tags\":[\"旅行\"],"
            + "\"category\":\"生活\",\"summary\":\"去成都吃火锅。\"}]}");
        await rejected.Vm.OrganizeCommand.ExecuteAsync(null);
        await rejected.Vm.ConfirmPreviewCommand.ExecuteAsync(null);
        rejected.Vm.RejectSuggestionCommand.Execute(
            Assert.Single(rejected.Vm.Suggestions));
        Assert.Empty(rejected.Tags.Assignments);
        Assert.Empty(rejected.Categories.Categories);
        Assert.DoesNotContain("摘要", rejected.Diary.Entries[0].Content);

        await f.Vm.ApproveSuggestionCommand.ExecuteAsync(card);
        Assert.True(card.IsApplied);
        Assert.Single(f.Tags.Assignments);
        Assert.Equal("旅行", f.Tags.Tags.Single().Name);
        Assert.Equal("生活", f.Categories.Categories.Single().Name);
        Assert.Equal(
            f.Categories.Categories.Single().Id, f.Diary.Entries[0].CategoryId);
        Assert.StartsWith("> 摘要：去成都吃火锅。", f.Diary.Entries[0].Content);
    }

    [Fact]
    public async Task ViewModel_SaveChannel_KeyGoesToCustodyNotSettings()
    {
        var f = await NewFixtureAsync();
        f.Vm.BaseUrl = "https://api.other.example/v1";
        f.Vm.Model = "model-y";
        f.Vm.ApiKey = "sk-new-secret";
        await f.Vm.SaveChannelCommand.ExecuteAsync(null);
        Assert.Equal("sk-new-secret", f.Custody.Stored!.ApiKey);
        Assert.Equal(string.Empty, f.Vm.ApiKey); // cleared from the form
        Assert.False(f.Vm.ShowApiKey);
        // Settings only ever held the switch/tier.
        Assert.Equal(
            "L0", await f.Settings.GetAsync(SettingKeys.AiPrivacyLevel, "L0"));
    }

    [Fact]
    public async Task ViewModel_ToolTable_HasNoVault()
    {
        var f = await NewFixtureAsync();
        Assert.All(f.Vm.RegisteredTools, tool =>
            Assert.DoesNotContain(
                "vault", tool.Name, StringComparison.OrdinalIgnoreCase));
    }

    // ---- narrow layout guard (390 / 360) ----

    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void AiPage_AtPhoneWidths_TabsAndInputFitScreen()
    {
        var f = NewFixtureAsync().GetAwaiter().GetResult();
        Session.Dispatch(() =>
        {
            foreach (var width in new[] { 390.0, 360.0 })
            {
                var view = new AiChatView { DataContext = f.Vm };
                var window = new Window { Width = width, Height = 844, Content = view };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                foreach (var name in new[] { "BackButton", "QuestionBox" })
                {
                    var control = view.GetVisualDescendants().OfType<Control>()
                        .Single(c => c.Name == name);
                    Assert.True(control.IsVisible, $"{name} hidden at {width}px");
                    var origin = control.TranslatePoint(new Point(0, 0), view)!.Value;
                    Assert.True(origin.X >= -0.5
                                && origin.X + control.Bounds.Width <= width + 0.5,
                        $"{name} overflows at {width}px: x={origin.X} w={control.Bounds.Width}");
                }

                // Actual-render screenshot for review when requested
                // (SHIGUANG_SCREENSHOT_DIR), the editor-mockup pattern.
                var shotDir = Environment.GetEnvironmentVariable(
                    "SHIGUANG_SCREENSHOT_DIR");
                if (!string.IsNullOrEmpty(shotDir) && width == 390.0)
                {
                    f.Vm.Messages.Add(new AiChatMessageViewModel
                    {
                        IsUser = true,
                        Text = "今年我做了什么？花了多少钱？",
                    });
                    f.Vm.Messages.Add(new AiChatMessageViewModel
                    {
                        IsUser = false,
                        Text = "今年你写了日记，也去了一趟成都。支出以餐饮为主，金额都由本地算好。",
                        Sources = [new AiSource(
                            Guid.NewGuid(), new DateOnly(2026, 5, 12), "去成都")],
                    });
                    Dispatcher.UIThread.RunJobs();
                    Directory.CreateDirectory(shotDir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(shotDir, "ai-chat-390.png"));
                    f.Vm.ShowTabCommand.Execute("2");
                    Dispatcher.UIThread.RunJobs();
                    using var settingsFrame = window.CaptureRenderedFrame();
                    Assert.NotNull(settingsFrame);
                    settingsFrame.Save(Path.Combine(shotDir, "ai-channel-390.png"));
                }

                window.Close();
            }

            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
