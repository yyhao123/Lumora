using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Accounting;
using Shiguang.Core.Services;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// PC 五模块入主窗 (approved mockup shi-guang-pcduan-ce-bian-lan-
/// gai-ban-xiao-guo-tu): the five modules are resident pages in the
/// main window behind the 62px rail, not modal dialogs. These probes
/// pin the switch contract per module — diary saves + exit-syncs on
/// the way out, vault re-locks, SSH session and reading state
/// survive, shortcuts stay diary-scoped — plus the accounting
/// breakpoints and a headless five-page render at 1440 / 860
/// (SHIGUANG_SCREENSHOT_DIR saves the PNGs; demo data, not a device).
/// </summary>
public sealed class DesktopModuleShellTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    // ---- module switching / title ----

    [Fact]
    public async Task SwitchModule_CyclesFivePages_TitleFollows()
    {
        var fixture = DesktopShellFixture.Create();
        var shell = fixture.Shell;
        Assert.Equal(DesktopModule.Diary, shell.CurrentModule);

        foreach (var (module, title) in new[]
                 {
                     (DesktopModule.Accounting, "记账"),
                     (DesktopModule.Vault, "密码库"),
                     (DesktopModule.Ssh, "SSH"),
                     (DesktopModule.Reader, "小说"),
                     (DesktopModule.Diary, "日记"),
                 })
        {
            Assert.True(await shell.SwitchToModuleAsync(module));
            Assert.Equal(module, shell.CurrentModule);
            Assert.Equal(title, shell.CurrentModuleTitle);
        }

        // Rail command parameter form (Ctrl+1..5 / rail buttons).
        await shell.SwitchModuleCommand.ExecuteAsync("Vault");
        Assert.True(shell.IsVaultModule);
        await shell.SwitchModuleCommand.ExecuteAsync("Diary");
        Assert.True(shell.IsDiaryModule);
    }

    [Fact]
    public async Task ReportAndAiChat_AreInWindowPages_BackReturnsToOrigin()
    {
        var fixture = DesktopShellFixture.Create(
            accounting: CreateAccountingViewModel(out var service),
            report: new LocalReportViewModel(
                new FakeDiaryRepository(), service));
        var shell = fixture.Shell;

        await shell.SwitchToModuleAsync(DesktopModule.Accounting);
        await shell.OpenReportPageAsync(null);
        Assert.True(shell.IsReportModule);

        // The report page's own back button returns to accounting.
        fixture.Shell.Report!.CloseCommand.Execute(null);
        await WaitUntilAsync(() => shell.IsAccountingModule);
    }

    // ---- diary: save + exit-sync on the way out ----

    [Fact]
    public async Task LeavingDiary_SavesDirtyEntry_ThenSwitches()
    {
        var fixture = DesktopShellFixture.Create();
        var entry = fixture.SeedEntry(
            DateOnly.FromDateTime(DateTime.Now), "原标题");
        fixture.Shell.DiaryEditor.LoadEntry(entry);
        fixture.Shell.DiaryEditor.Title = "切走前改的标题";
        Assert.True(fixture.Shell.DiaryEditor.IsDirty);

        Assert.True(await fixture.Shell.SwitchToModuleAsync(DesktopModule.Reader));

        Assert.False(fixture.Shell.DiaryEditor.IsDirty);
        Assert.Equal("切走前改的标题",
            fixture.DiaryRepository.Entries.Single(e => e.Id == entry.Id).Title);
        Assert.True(fixture.Shell.IsReaderModule);
        // Back on the diary page the same editor state is resident.
        Assert.True(await fixture.Shell.SwitchToModuleAsync(DesktopModule.Diary));
        Assert.Equal("切走前改的标题", fixture.Shell.DiaryEditor.Title);
    }

    [Fact]
    public void LeavingDiary_ExitSyncRound_IsWiredOnceInSwitchPath()
    {
        // The coordinator's own pending-count gate (no pending = no
        // request) is covered by SyncTriggerUxTests; here we pin that
        // the module switch is the exit-edit trigger, exactly once.
        var code = ReadRepoFile(
            "Shiguang.App", "ViewModels", "MainViewModel.DesktopShell.cs");
        Assert.Equal(1, CountOccurrences(code, "NotifyEditorExitedAsync()"));
        Assert.Contains("WaitForPendingSavesAsync()", code);
        Assert.Contains("Desktop.Module.SaveFailedStay", code);
    }

    // ---- vault: re-lock on the way out ----

    [Fact]
    public async Task LeavingVault_Relocks_ReturnNeedsMasterPassword()
    {
        var fixture = DesktopShellFixture.Create();
        Assert.True(fixture.VaultSession.IsUnlocked);

        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Vault);
        Assert.True(fixture.Vault.IsListPage);

        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Accounting);
        Assert.False(fixture.VaultSession.IsUnlocked);

        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Vault);
        Assert.True(fixture.Vault.IsUnlockPage);
    }

    // ---- SSH: session survives module switches ----

    private sealed class FakeShellConnection : ISshShellConnection
    {
        public Stream Output { get; } = new MemoryStream();
        public bool IsConnected => !Disposed;
        public bool Disposed { get; private set; }
        public event Action<int>? Exited { add { } remove { } }
        public void Write(ReadOnlySpan<byte> data) { }
        public void Resize(int columns, int rows) { }
        public Task<int> WaitForExitAsync(CancellationToken cancellationToken) =>
            Task.Delay(Timeout.Infinite, cancellationToken)
                .ContinueWith(_ => 0, cancellationToken);
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeSshConnectionService(FakeShellConnection shell)
        : ISshConnectionService
    {
        public int ConnectCalls { get; private set; }

        public Task<SshSessionOutcome> ConnectAsync(
            Guid entryId, int columns, int rows,
            CancellationToken cancellationToken = default)
        {
            ConnectCalls++;
            return Task.FromResult<SshSessionOutcome>(new SshSessionConnected(
                new SshSession(entryId, "橙子派", "pi@10.0.0.29:22",
                    "password", "SSH-2.0-OpenSSH_9.6", "SHA256:AAAA", shell)));
        }

        public Task<SshSessionOutcome> AcceptTrustAndConnectAsync(
            SshHostKeyChallenge challenge, int columns, int rows,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Fact]
    public async Task SshSession_SurvivesModuleSwitches_GreenDotState()
    {
        var shellConnection = new FakeShellConnection();
        var service = new FakeSshConnectionService(shellConnection);
        var fixture = DesktopShellFixture.Create(sshConnectionService: service);
        var host = new SshHostItemViewModel(
            Guid.NewGuid(),
            new SshHostEntryPayload
            {
                Name = "橙子派", Host = "10.0.0.29", Port = 22, Username = "pi",
            },
            DateTimeOffset.Now);

        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Ssh);
        await fixture.Shell.OpenTerminalPageAsync(host);
        Assert.True(fixture.Shell.Terminal.IsConnected);
        Assert.True(fixture.Shell.IsSshConnected);
        Assert.True(fixture.Shell.IsSshTerminalPage);

        // Wander off and back: no disconnect, no reconnect, the
        // terminal page is still the SSH page's face.
        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Diary);
        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Reader);
        Assert.True(fixture.Shell.Terminal.IsConnected);
        Assert.False(shellConnection.Disposed);
        await fixture.Shell.SwitchToModuleAsync(DesktopModule.Ssh);
        Assert.True(fixture.Shell.IsSshTerminalPage);
        Assert.Equal(1, service.ConnectCalls);
    }

    // ---- shortcuts stay diary-scoped ----

    [Fact]
    public async Task DiaryShortcuts_DoNotFireOnOtherModulePages()
    {
        var fixture = DesktopShellFixture.Create();
        var shell = fixture.Shell;
        var focusRequests = 0;
        shell.FocusSearchRequested += (_, _) => focusRequests++;

        await shell.SwitchToModuleAsync(DesktopModule.Reader);
        var entriesBefore = fixture.DiaryRepository.Entries.Count;
        await shell.NewDiaryCommand.ExecuteAsync(null);
        shell.FocusSearchCommand.Execute(null);
        shell.SaveCommand.Execute(null);
        Assert.Equal(entriesBefore, fixture.DiaryRepository.Entries.Count);
        Assert.Equal(0, focusRequests);

        await shell.SwitchToModuleAsync(DesktopModule.Diary);
        shell.FocusSearchCommand.Execute(null);
        Assert.Equal(1, focusRequests);
    }

    [Fact]
    public void KeyBindings_ModuleShortcutsAndVaultChordExist()
    {
        var axaml = ReadRepoFile("Shiguang.App", "Views", "MainView.axaml");
        foreach (var (gesture, parameter) in new[]
                 {
                     ("Ctrl+1", "Diary"), ("Ctrl+2", "Accounting"),
                     ("Ctrl+3", "Vault"), ("Ctrl+4", "Ssh"),
                     ("Ctrl+5", "Reader"),
                 })
        {
            Assert.Contains(
                $"Gesture=\"{gesture}\" Command=\"{{Binding SwitchModuleCommand}}\" CommandParameter=\"{parameter}\"",
                axaml);
        }

        // Ctrl+Shift+P now switches to the vault page (same command,
        // no dialog behind it any more).
        Assert.Contains(
            "Gesture=\"Ctrl+Shift+P\" Command=\"{Binding OpenVaultCommand}\"", axaml);
    }

    // ---- accounting breakpoints (embedded desktop hosting) ----

    [HostedFact]
    public void AccountingEmbedded_ThreeBreakpoints_NoBackButton()
    {
        RunSync(() =>
        {
            var viewModel = CreateAccountingViewModel(out _);
            viewModel.PrepareAsync(autoSync: false).GetAwaiter().GetResult();
            var view = new AccountingView
            {
                DataContext = viewModel,
                IsEmbeddedInDesktopShell = true,
            };
            var window = new Window { Content = view, Width = 1378, Height = 820 };
            window.Show();
            Pump(300);
            Assert.Equal("Wide", view.LayoutTier);
            Assert.True(Find<ScrollViewer>(view, "LeftPanel").IsVisible);
            Assert.True(Find<ScrollViewer>(view, "RightPanel").IsVisible);

            window.Width = 1024 - 62; // content of a 1024 window
            Pump(300);
            Assert.Equal("Mid", view.LayoutTier);
            Assert.True(Find<ScrollViewer>(view, "LeftPanel").IsVisible);
            Assert.False(Find<ScrollViewer>(view, "RightPanel").IsVisible);
            Assert.True(Find<Grid>(view, "WealthCardsHost").IsVisible);

            window.Width = 860 - 62; // content of the minimum window
            Pump(300);
            Assert.Equal("Single", view.LayoutTier);
            Assert.False(Find<ScrollViewer>(view, "LeftPanel").IsVisible);
            Assert.False(Find<ScrollViewer>(view, "RightPanel").IsVisible);
            Assert.True(Find<Border>(view, "SummaryCard").IsVisible);
            Assert.True(Find<Grid>(view, "DesktopHeader").IsVisible);
            Assert.False(Find<Grid>(view, "PhoneHeader").IsVisible);
            Assert.False(Find<Button>(view, "DesktopBackButton").IsVisible);
            Assert.False(Find<Button>(view, "PhoneBackButton").IsVisible);
            // No horizontal overflow at the minimum content width.
            Assert.True(view.Bounds.Width <= 860 - 62 + 1);

            window.Close();
        });
    }

    // ---- structure: rail + diary header + resident pages ----

    [HostedFact]
    public void MainView_ModuleRail_DiaryHeaderNav_PagesResident()
    {
        RunSync(() =>
        {
            var fixture = DesktopShellFixture.Create(
                accounting: CreateAccountingViewModel(out _));
            fixture.SeedEntry(DateOnly.FromDateTime(DateTime.Now), "今天的一篇");
            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1440, Height = 900 };
            window.Show();
            Pump(400);

            var rail = view.GetVisualDescendants().OfType<Border>()
                .Single(pane => pane.Name == "NavigationPane");
            Assert.Equal(62, rail.Bounds.Width);
            foreach (var name in new[]
                     {
                         "ModuleDiaryButton", "ModuleAccountingButton",
                         "ModuleVaultButton", "ModuleSshButton",
                         "ModuleReaderButton", "ModuleSyncButton",
                         "ModuleSettingsButton",
                     })
            {
                var button = view.GetVisualDescendants().OfType<Button>()
                    .Single(b => b.Name == name);
                Assert.True(button.IsEffectivelyVisible, name);
            }

            // Diary-internal nav all present in the list header:
            // 写今天 on the rail top + 全部/收藏/日历/时间线 + 分类/标签/统计.
            Assert.NotNull(view.GetVisualDescendants().OfType<Button>()
                .SingleOrDefault(b => b.Name == "WriteTodayRailButton"));
            var chipLabels = view.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("diary-chip"))
                .Select(b => b.Content as string
                             ?? b.GetVisualDescendants().OfType<TextBlock>()
                                 .FirstOrDefault()?.Text)
                .ToList();
            foreach (var label in new[]
                     { "全部", "收藏", "日历", "时间线", "分类", "标签", "统计" })
            {
                Assert.Contains(label, chipLabels);
            }

            // Switch to accounting: page builds once, diary page
            // hides but stays in the tree (editor not unloaded).
            fixture.Shell.SwitchToModuleAsync(DesktopModule.Accounting)
                .GetAwaiter().GetResult();
            Pump(400);
            var accounting = view.GetVisualDescendants()
                .OfType<AccountingView>().Single();
            Assert.True(accounting.IsEffectivelyVisible);
            Assert.True(accounting.IsEmbeddedInDesktopShell);
            var editor = view.GetVisualDescendants()
                .OfType<DiaryEditorView>().Single();
            Assert.False(editor.IsEffectivelyVisible);
            Assert.True(editor.SuppressNativeSurfaces);

            fixture.Shell.SwitchToModuleAsync(DesktopModule.Diary)
                .GetAwaiter().GetResult();
            Pump(300);
            Assert.True(editor.IsEffectivelyVisible);
            Assert.False(editor.SuppressNativeSurfaces);
            // Same accounting view instance retained for next visit.
            fixture.Shell.SwitchToModuleAsync(DesktopModule.Accounting)
                .GetAwaiter().GetResult();
            Pump(300);
            Assert.Same(accounting, view.GetVisualDescendants()
                .OfType<AccountingView>().Single());

            window.Close();
        });
    }

    // ---- five-page render at 1440 and 860 (demo data) ----

    [HostedFact]
    public void FiveModulePages_Render1440And860()
    {
        RunSync(() =>
        {
            var accounting = CreateAccountingViewModel(out _);
            var fixture = DesktopShellFixture.Create(accounting: accounting);
            var today = DateOnly.FromDateTime(DateTime.Now);
            foreach (var (daysAgo, title) in new[]
                     {
                         (0, "把侧边栏改版对着效果图过了一遍"),
                         (1, "同步可靠性修复"),
                         (1, "附件加密定版"),
                         (2, "硬件的想法"),
                         (3, "打赏双通道上线"),
                         (4, "AI 接入的方向"),
                     })
            {
                fixture.SeedEntry(today.AddDays(-daysAgo), title);
            }

            foreach (var (title, author, chapters) in new[]
                     {
                         ("三体", "刘慈欣", 36), ("长安的荔枝", "马伯庸", 6),
                         ("活着", "余华", 12), ("明朝那些事儿", "当年明月", 180),
                         ("置身事内", "兰小欢", 8), ("人类简史", "尤瓦尔·赫拉利", 20),
                     })
            {
                var book = new ReaderBookRecord
                {
                    Title = title, Author = author, Format = "txt",
                    ChapterCount = chapters, TotalChars = chapters * 9000,
                };
                fixture.ReaderRepository.Books[book.Id] = book;
            }

            var view = new MainView { DataContext = fixture.Shell };
            var window = new Window { Content = view, Width = 1440, Height = 900 };
            window.Show();
            Pump(600);
            fixture.Shell.DiaryList.LoadAsync().GetAwaiter().GetResult();
            Pump(400);
            Shot(window, "01-diary-1440.png");

            Switch(fixture, DesktopModule.Accounting);
            Shot(window, "02-accounting-1440.png");

            Switch(fixture, DesktopModule.Ssh);
            foreach (var (name, host, user) in new[]
                     {
                         ("橙子派", "10.0.0.29", "pi"),
                         ("云服务器", "云服务器", "root"),
                         ("家里软路由", "192.168.1.1", "root"),
                     })
            {
                fixture.Servers.Hosts.Add(new SshHostItemViewModel(
                    Guid.NewGuid(),
                    new SshHostEntryPayload
                    {
                        Name = name, Host = host, Port = 22, Username = user,
                    },
                    DateTimeOffset.Now));
            }

            Pump(300);
            Shot(window, "04-ssh-1440.png");

            Switch(fixture, DesktopModule.Reader);
            Shot(window, "05-reader-1440.png");

            window.Width = 860;
            window.Height = 700;
            Pump(400);
            Switch(fixture, DesktopModule.Diary);
            Shot(window, "01-diary-860.png");
            Switch(fixture, DesktopModule.Accounting);
            Shot(window, "02-accounting-860.png");
            Switch(fixture, DesktopModule.Ssh);
            if (fixture.Servers.Hosts.Count == 0)
            {
                // Prepare reloaded from the (empty) demo repository;
                // re-seed the same demo hosts for the narrow shot.
                foreach (var (name, host, user) in new[]
                         {
                             ("橙子派", "10.0.0.29", "pi"),
                             ("云服务器", "云服务器", "root"),
                             ("家里软路由", "192.168.1.1", "root"),
                         })
                {
                    fixture.Servers.Hosts.Add(new SshHostItemViewModel(
                        Guid.NewGuid(),
                        new SshHostEntryPayload
                        {
                            Name = name, Host = host, Port = 22, Username = user,
                        },
                        DateTimeOffset.Now));
                }

                Pump(300);
            }

            Shot(window, "04-ssh-860.png");
            Switch(fixture, DesktopModule.Reader);
            Shot(window, "05-reader-860.png");

            fixture.VaultSession.Lock();
            Switch(fixture, DesktopModule.Vault);
            Assert.True(fixture.Vault.IsUnlockPage);
            Shot(window, "03-vault-locked-860.png");
            window.Width = 1440;
            window.Height = 900;
            Pump(400);
            Shot(window, "03-vault-locked-1440.png");

            window.Close();
        });
    }

    private static void Switch(DesktopShellFixture fixture, DesktopModule module)
    {
        fixture.Shell.SwitchToModuleAsync(module).GetAwaiter().GetResult();
        Pump(500);
    }

    private static void Shot(Window window, string name)
    {
        Pump(250);
        var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        Directory.CreateDirectory(dir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(dir, name));
    }

    // ---- accounting demo data (same shape as the redesign render) ----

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
        public Dictionary<Guid, AccountingEnvelopeDto> Rows { get; } = [];
        public Dictionary<string, string> Kv { get; } = [];
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>(
                Rows.Values.Select(r => r.Clone()).ToList());
        public Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken ct = default)
        {
            Rows[envelope.Id] = envelope.Clone();
            return Task.CompletedTask;
        }
        public Task<string?> GetKvAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Kv.GetValueOrDefault(key));
        public Task SetKvAsync(string key, string value, CancellationToken ct = default)
        {
            Kv[key] = value;
            return Task.CompletedTask;
        }
    }

    internal static AccountingViewModel CreateAccountingViewModel(
        out AccountingService service)
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]))
            .GetAwaiter().GetResult();
        service = new AccountingService(new MemoryAccountingStore(), session);
        var today = DateOnly.FromDateTime(DateTime.Now);
        var snapshot = service.LoadAsync().GetAwaiter().GetResult();
        AccountingRecord Cat(string code) =>
            snapshot.Categories.Single(c => c.Payload.SemanticCode == code);
        var account = snapshot.Accounts[0];
        foreach (var (code, type, minor, daysAgo, merchant, note) in new[]
                 {
                     ("food", AccountingTxType.Expense, 1_800L, 0, "楼下粉店", ""),
                     ("transport", AccountingTxType.Expense, 6_800L, 0, "打车回家", ""),
                     ("shopping", AccountingTxType.Expense, 25_900L, 1, "机械键盘键帽", ""),
                     ("housing", AccountingTxType.Expense, 51_200L, 1, "物业费", ""),
                     ("food", AccountingTxType.Expense, 36_800L, 1, "超市采购", ""),
                     ("salary", AccountingTxType.Income, 420_850L, 1, "项目结款", ""),
                     ("food", AccountingTxType.Expense, 3_200L, 2, "咖啡", ""),
                     ("transport", AccountingTxType.Expense, 3_600L, 2, "地铁充值", ""),
                 })
        {
            service.SaveAsync(AccountingRecordKind.Transaction, null,
                new AccountingPayloadDto
                {
                    LedgerId = snapshot.DefaultLedger!.Id,
                    TxType = type,
                    AmountMinor = minor,
                    CategoryId = Cat(code).Id,
                    AccountId = account.Id,
                    OccurredOn = today.AddDays(-daysAgo).ToString("yyyy-MM-dd"),
                    Merchant = merchant,
                    Note = note,
                }).GetAwaiter().GetResult();
        }

        service.SetBudgetAsync(snapshot.DefaultLedger!.Id,
            today.ToString("yyyy-MM"), 600_000).GetAwaiter().GetResult();
        var bank = snapshot.AssetCategories
            .Single(c => c.Payload.SemanticCode == "asset_bank");
        service.SaveSavingsGoalAsync(null, "换新手机", 600_000, 245_000, 80_000, bank.Id)
            .GetAwaiter().GetResult();
        service.SaveSavingsGoalAsync(null, "旅行基金", 1_000_000, 820_000, 30_000, null)
            .GetAwaiter().GetResult();
        service.UpdateAssetBalanceAsync(bank.Id, 3_830_000).GetAwaiter().GetResult();
        var cash = snapshot.AssetCategories
            .Single(c => c.Payload.SemanticCode == "asset_cash");
        service.UpdateAssetBalanceAsync(cash.Id, 512_000).GetAwaiter().GetResult();
        var fund = snapshot.AssetCategories
            .Single(c => c.Payload.SemanticCode == "asset_fund");
        service.UpdateAssetBalanceAsync(fund.Id, 2_500_000).GetAwaiter().GetResult();
        var stock = snapshot.AssetCategories
            .Single(c => c.Payload.SemanticCode == "asset_stock");
        service.UpdateAssetBalanceAsync(stock.Id, 1_800_000).GetAwaiter().GetResult();

        return new AccountingViewModel(service);
    }

    // ---- plumbing ----

    private static T Find<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(condition());
    }

    private static int CountOccurrences(string text, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }

        return count;
    }

    private static string ReadRepoFile(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !File.Exists(Path.Combine(directory.FullName, "Shiguang.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(
            [directory.FullName, .. parts]));
    }

    private static void RunSync(Action scenario)
    {
        Session.Dispatch(() =>
        {
            scenario();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static void Pump(int milliseconds)
    {
        var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(milliseconds);
        while (DateTime.UtcNow < until)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
