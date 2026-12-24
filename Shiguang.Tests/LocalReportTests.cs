using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Reports;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// P0 本地年报/月报: deterministic local aggregation口径 (cross-year /
/// cross-month boundaries, refund netting, transfers excluded,
/// conflict-inbox and recycled rows excluded, locked = zero
/// amounts, empty period), the view-model's lock/hide-amounts
/// behavior, and the narrow-width layout guard.
/// </summary>
public sealed class LocalReportTests
{
    private static readonly Guid Food = Guid.NewGuid();
    private static readonly Guid Transport = Guid.NewGuid();
    private static readonly Guid Salary = Guid.NewGuid();

    private static AccountingRecord Tx(
        AccountingTxType type, long minor, string date, Guid category,
        AccountingRecordKind kind = AccountingRecordKind.Transaction,
        bool deleted = false, bool recycled = false) => new(
        new AccountingEnvelopeDto
        {
            Id = Guid.NewGuid(),
            Kind = kind,
            Deleted = deleted,
            VersionId = Guid.NewGuid().ToString("N"),
        },
        new AccountingPayloadDto
        {
            TxType = type,
            AmountMinor = minor,
            OccurredOn = date,
            CategoryId = category,
            AccountId = Guid.NewGuid(),
            ToAccountId = type == AccountingTxType.Transfer ? Guid.NewGuid() : null,
            RecycledAt = recycled ? DateTimeOffset.UtcNow : null,
        });

    private static AccountingRecord Category(Guid id, string name) => new(
        new AccountingEnvelopeDto
        {
            Id = id,
            Kind = AccountingRecordKind.Category,
            VersionId = Guid.NewGuid().ToString("N"),
        },
        new AccountingPayloadDto { Name = name });

    private static DiaryEntry Entry(
        string date, string title, int words = 100, string? mood = null,
        bool deleted = false) => new()
    {
        Title = title,
        DiaryDate = DateOnly.Parse(date),
        WordCount = words,
        Mood = mood,
        DeletedAt = deleted ? DateTimeOffset.UtcNow : null,
        CreatedAt = DateTimeOffset.Parse(date + "T12:00:00Z"),
    };

    private static AccountingSnapshot Snapshot(params AccountingRecord[] records) =>
        new() { Records = records };

    [Fact]
    public void YearReport_CrossYearBoundary_RefundNets_TransferAndConflictExcluded()
    {
        var snapshot = Snapshot(
            Category(Food, "餐饮"),
            Category(Salary, "工资"),
            // In 2026:
            Tx(AccountingTxType.Income, 1_000_000, "2026-01-15", Salary),
            Tx(AccountingTxType.Expense, 50_000, "2026-12-31", Food),
            // Refund: negative expense nets into category + month.
            Tx(AccountingTxType.Expense, -20_000, "2026-12-31", Food),
            // Transfer never counts as income/expense.
            Tx(AccountingTxType.Transfer, 999_900, "2026-06-01", Food),
            // Conflict-inbox copy and recycled row never count.
            Tx(AccountingTxType.Expense, 777_700, "2026-06-02", Food,
                kind: AccountingRecordKind.Conflict),
            Tx(AccountingTxType.Expense, 666_600, "2026-06-03", Food, recycled: true),
            Tx(AccountingTxType.Expense, 555_500, "2026-06-04", Food, deleted: true),
            // Outside the year on both sides:
            Tx(AccountingTxType.Expense, 11_100, "2025-12-31", Food),
            Tx(AccountingTxType.Income, 22_200, "2027-01-01", Salary));
        var entries = new[]
        {
            Entry("2025-12-31", "去年"),
            Entry("2026-01-01", "元旦", words: 300, mood: "开心"),
            Entry("2026-01-01", "元旦二", words: 200, mood: "开心"),
            Entry("2026-12-31", "跨年夜", words: 500, mood: "平静"),
            Entry("2027-01-01", "明年"),
            Entry("2026-05-01", "已删除", deleted: true),
        };

        var report = new LocalReportService().Build(
            LocalReportKind.Year, 2026, 6, entries, snapshot);

        Assert.Equal(1_000_000, report.IncomeMinor);
        Assert.Equal(30_000, report.ExpenseMinor);
        Assert.Equal(970_000, report.NetMinor);
        // Income + expense + refund + transfer (counted as a
        // transaction, never as income/expense).
        Assert.Equal(4, report.TransactionCount);
        var food = Assert.Single(report.CategoryRanking);
        Assert.Equal(Food, food.CategoryId);
        Assert.Equal(30_000, food.ExpenseMinor);
        Assert.Equal(2, food.TransactionCount);
        Assert.Equal(12, report.MonthlyTrend.Count);
        Assert.Equal(30_000, report.MonthlyTrend[11].ExpenseMinor);
        Assert.Empty(report.DailyTrend);

        Assert.Equal(3, report.DiaryEntryCount);
        Assert.Equal(1000, report.DiaryWordCount);
        Assert.Equal(2, report.DiaryActiveDays);
        Assert.Equal(
            [("开心", 2), ("平静", 1)],
            report.MoodDistribution.Select(m => (m.Mood, m.Count)).ToArray());
        Assert.Equal(
            ["2026-01", "2026-12"],
            report.Highlights.Select(h => h.Month).ToArray());
        Assert.Equal(
            ["元旦", "元旦二"],
            report.Highlights[0].Items.Select(i => i.Title).ToArray());
        Assert.False(report.IsEmpty);
    }

    [Fact]
    public void MonthReport_CrossMonthBoundary_DailyTrendAndCategoryRanking()
    {
        var snapshot = Snapshot(
            Category(Food, "餐饮"),
            Category(Transport, "交通"),
            Tx(AccountingTxType.Expense, 10_000, "2026-11-30", Food),
            Tx(AccountingTxType.Expense, 30_000, "2026-12-01", Food),
            Tx(AccountingTxType.Expense, 5_000, "2026-12-01", Transport),
            Tx(AccountingTxType.Income, 80_000, "2026-12-31", Salary),
            Tx(AccountingTxType.Expense, 99_900, "2027-01-01", Food));
        var entries = new[]
        {
            Entry("2026-11-30", "十一月"),
            Entry("2026-12-15", "十二月", mood: "疲惫"),
        };

        var report = new LocalReportService().Build(
            LocalReportKind.Month, 2026, 12, entries, snapshot);

        Assert.Equal(80_000, report.IncomeMinor);
        Assert.Equal(35_000, report.ExpenseMinor);
        Assert.Equal(45_000, report.NetMinor);
        Assert.Equal(3, report.TransactionCount);
        Assert.Equal(
            [(Food, 30_000L), (Transport, 5_000L)],
            report.CategoryRanking.Select(c => (c.CategoryId, c.ExpenseMinor)).ToArray());
        Assert.Equal(31, report.DailyTrend.Count);
        Assert.Equal(35_000, report.DailyTrend[0].ExpenseMinor);
        Assert.Equal(80_000, report.DailyTrend[30].IncomeMinor);
        Assert.Empty(report.MonthlyTrend);
        Assert.Equal(1, report.DiaryEntryCount);
        Assert.Equal("2026-12", Assert.Single(report.Highlights).Month);
    }

    [Fact]
    public void LockedSnapshot_ZeroAmounts_AndEmptyPeriod()
    {
        var service = new LocalReportService();

        // Locked: no snapshot reaches the report at all.
        var locked = service.Build(
            LocalReportKind.Year, 2026, 1, [], snapshot: null);
        Assert.Equal(0, locked.IncomeMinor);
        Assert.Equal(0, locked.ExpenseMinor);
        Assert.Equal(0, locked.NetMinor);
        Assert.Equal(0, locked.TransactionCount);
        Assert.Empty(locked.CategoryRanking);
        Assert.Empty(locked.MonthlyTrend);
        Assert.True(locked.IsEmpty);

        // Empty period with an (empty) unlocked snapshot.
        var empty = service.Build(
            LocalReportKind.Month, 2024, 2, [], Snapshot());
        Assert.True(empty.IsEmpty);
        Assert.Equal(0, empty.DiaryEntryCount);
        Assert.Empty(empty.Highlights);
        Assert.Empty(empty.MoodDistribution);
        Assert.Equal(29, empty.DailyTrend.Count); // 2024 is a leap year
    }

    [Fact]
    public void AvailableYears_UnionsDiaryAndAccounting_CurrentYearAlwaysPresent()
    {
        var snapshot = Snapshot(
            Tx(AccountingTxType.Expense, 100, "2024-03-01", Food));
        var years = LocalReportService.AvailableYears(
            [Entry("2025-06-01", "x")], snapshot, currentYear: 2026);
        Assert.Equal([2026, 2025, 2024], years);
    }

    // ---- view-model: lock clears, hide-amounts masks ----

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

    private sealed class MemoryStore : IAccountingStore
    {
        public Dictionary<string, string> Kv { get; } = [];
        public Task<IReadOnlyList<AccountingEnvelopeDto>> LoadAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AccountingEnvelopeDto>>([]);
        public Task UpsertAsync(AccountingEnvelopeDto envelope, CancellationToken ct = default) =>
            Task.CompletedTask;
        public Task<string?> GetKvAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Kv.GetValueOrDefault(key));
        public Task SetKvAsync(string key, string value, CancellationToken ct = default)
        {
            Kv[key] = value;
            return Task.CompletedTask;
        }
    }

    private static async Task<(LocalReportViewModel Vm, DiaryEncryptionSession Session, MemoryStore Store)>
        NewViewModelAsync(bool unlock, DateOnly? today = null)
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        await session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes]));
        if (!unlock)
        {
            session.Lock();
        }

        var store = new MemoryStore();
        var diary = new FakeDiaryRepository();
        diary.Entries.Add(Entry(
            DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd"),
            "今天", mood: "开心"));
        var vm = new LocalReportViewModel(
            diary, new AccountingService(store, session),
            todayProvider: today is { } fixedToday
                ? () => fixedToday
                : null);
        return (vm, session, store);
    }

    [Fact]
    public async Task ViewModel_Locked_ZeroAmountsNoDiaryFacts()
    {
        var (vm, _, _) = await NewViewModelAsync(unlock: false);
        await vm.PrepareAsync();
        Assert.True(vm.IsLocked);
        Assert.Equal(string.Empty, vm.IncomeText);
        Assert.Equal(string.Empty, vm.ExpenseText);
        Assert.Equal(string.Empty, vm.DiarySummaryText);
        Assert.Empty(vm.HighlightGroups);
        Assert.Empty(vm.CategoryBars);
    }

    [Fact]
    public async Task ViewModel_Unlocked_ThenLockClears_HideAmountsMasks()
    {
        var (vm, session, store) = await NewViewModelAsync(unlock: true);
        await vm.PrepareAsync();
        Assert.False(vm.IsLocked);
        Assert.NotEqual(string.Empty, vm.IncomeText);
        Assert.Single(vm.HighlightGroups);

        vm.ToggleHideAmountsCommand.Execute(null);
        Assert.Equal("1", store.Kv[AccountingKvKeys.HideAmounts]);
        Assert.DoesNotContain("¥", vm.IncomeText);
        Assert.DoesNotContain("¥", vm.ExpenseText);

        session.Lock();
        vm.ClearForLock();
        Assert.True(vm.IsLocked);
        Assert.Equal(string.Empty, vm.IncomeText);
        Assert.Empty(vm.HighlightGroups);
        Assert.Empty(vm.Years);
    }

    [Fact]
    public async Task ViewModel_PresetMonth_OpensMonthReport()
    {
        var (vm, _, _) = await NewViewModelAsync(unlock: true);
        await vm.PrepareAsync("2025-03");
        Assert.True(vm.IsMonth);
        Assert.Equal(2025, vm.Year);
        Assert.Equal(3, vm.Month);
        vm.PreviousPeriodCommand.Execute(null);
        Assert.Equal(2, vm.Month);
        vm.ShowYearCommand.Execute(null);
        Assert.True(vm.IsYear);
    }


    // ---- beautified report口径 (2026-12-24 mockup) ----

    [Fact]
    public void MonthReport_IncomeExpenseCounts_MoodDots_WritingSeries()
    {
        var snapshot = Snapshot(
            Category(Food, "餐饮"),
            Tx(AccountingTxType.Expense, 1_000, "2026-12-18", Food),
            Tx(AccountingTxType.Expense, 2_000, "2026-12-23", Food),
            Tx(AccountingTxType.Income, 5_000, "2026-12-15", Salary),
            Tx(AccountingTxType.Transfer, 9_900, "2026-12-16", Food));
        var entries = new[]
        {
            Entry("2026-12-01", "a", words: 700, mood: "平静"),
            Entry("2026-12-01", "b", words: 300),
            Entry("2026-12-02", "c", words: 1_800, mood: "开心"),
        };
        var report = new LocalReportService().Build(
            LocalReportKind.Month, 2026, 12, entries, snapshot);
        Assert.Equal(1, report.IncomeTransactionCount);
        Assert.Equal(2, report.ExpenseTransactionCount);
        // One dot per entry, tagged first, untagged last.
        Assert.Equal(["平静", "开心", null], report.MoodEntryDots);
        Assert.Equal(31, report.DailyWriting.Count);
        Assert.Equal(1_000, report.DailyWriting[0].WordCount);
        Assert.Equal(2, report.DailyWriting[0].EntryCount);
        Assert.Empty(report.MonthlyWriting);

        var year = new LocalReportService().Build(
            LocalReportKind.Year, 2026, 12, entries, snapshot);
        Assert.Equal(365, year.DailyWriting.Count);
        Assert.Equal(12, year.MonthlyWriting.Count);
        Assert.Equal(2_800, year.MonthlyWriting[11].WordCount);
        Assert.Equal(2, year.MonthlyWriting[11].ActiveDays);
    }

    [Fact]
    public void LargestRemainderPercents_SumToExactly100()
    {
        Assert.Equal([44, 29, 27],
            LocalReportViewModel.LargestRemainderPercents([3_000, 2_000, 1_800]));
        Assert.Equal([34, 33, 33],
            LocalReportViewModel.LargestRemainderPercents([1, 1, 1]));
        Assert.Equal([0, 0],
            LocalReportViewModel.LargestRemainderPercents([0, 0]));
    }

    [Fact]
    public async Task ViewModel_EmptyPeriod_GoCurrentReturns_ArrowsBounded()
    {
        var (vm, _, _) = await NewViewModelAsync(unlock: true);
        await vm.PrepareAsync("2025-11");
        Assert.True(vm.IsEmpty);
        Assert.False(vm.ShowContent);
        Assert.True(vm.CanNext);
        vm.GoCurrentCommand.Execute(null);
        var today = DateOnly.FromDateTime(DateTime.Now);
        Assert.Equal(today.Year, vm.Year);
        Assert.Equal(today.Month, vm.Month);
        Assert.False(vm.CanNext);
        Assert.Equal(4, vm.Insights.Count);
        Assert.Equal(3, vm.MoneyStats.Count);
        Assert.Equal(4, vm.WritingStats.Count);
        vm.ShowYearCommand.Execute(null);
        Assert.Equal(6, vm.YearStats.Count);
        Assert.Equal(12, vm.Points.Count);
    }


    [Fact]
    public async Task ViewModel_NextYear_RollsIntoPickerAndBecomesDefault()
    {
        // Nothing is pinned to the year this was written: with
        // "today" in 2027 the picker gains 2027 and the report
        // defaults to it.
        var (vm, _, _) = await NewViewModelAsync(
            unlock: true, today: new DateOnly(2027, 1, 15));
        Assert.Equal(2027, vm.Year);
        Assert.Equal(1, vm.Month);
        await vm.PrepareAsync();
        Assert.Contains(2027, vm.Years);
        Assert.Equal(2027, vm.Years.Max());
        Assert.Equal(2027, vm.Year);
        Assert.False(vm.CanNext);
    }

    [HostedFact]
    public void Report_ViewBeforePrepare_YearPickerSelected_WritingTwoColumns()
    {
        // Device order (2026-12-24 screenshot): the view is
        // created and sized while Years/WritingStats are still
        // empty, PrepareAsync fills them afterwards. The year
        // picker must not stay blank and the writing overview
        // must land on the phone 2x2, not squeezed 4-across.
        var (vm, _, _) = NewViewModelAsync(unlock: true)
            .GetAwaiter().GetResult();
        vm.ShowMonthCommand.Execute(null);

        Session.Dispatch(async () =>
        {
            var view = new LocalReportView { DataContext = vm };
            var window = new Window
            {
                Width = 390,
                Height = 844,
                Content = view,
            };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            await vm.PrepareAsync();
            // Reload too: refilling Years must not blank it again.
            await vm.PrepareAsync();
            Dispatcher.UIThread.RunJobs();

            var yearPicker = view.GetVisualDescendants()
                .OfType<ComboBox>().Single(c => c.Name == "YearPicker");
            Assert.Equal(vm.Year, yearPicker.SelectedItem);
            Assert.Equal(DateTime.Now.Year, vm.Year);

            var writing = view.GetVisualDescendants()
                .OfType<ItemsControl>()
                .Single(c => c.Name == "WritingStatsList");
            var panel = writing.GetVisualDescendants()
                .OfType<UniformGrid>().First();
            Assert.Equal(2, panel.Columns);

            // 2x2 geometry: cells 1-2 share a row, cell 3 wraps
            // below, and no two cells overlap.
            var cells = panel.Children.OfType<Control>().ToList();
            Assert.Equal(4, cells.Count);
            var origins = cells
                .Select(c => c.TranslatePoint(new Point(0, 0), view)!.Value)
                .ToList();
            Assert.True(Math.Abs(origins[0].Y - origins[1].Y) < 1,
                "first two writing cells should share a row");
            Assert.True(origins[2].Y > origins[0].Y + 10,
                "third writing cell should wrap to the second row");
            for (var i = 0; i < cells.Count; i++)
            {
                for (var j = i + 1; j < cells.Count; j++)
                {
                    var overlapX = Math.Min(
                        origins[i].X + cells[i].Bounds.Width,
                        origins[j].X + cells[j].Bounds.Width)
                        - Math.Max(origins[i].X, origins[j].X);
                    var overlapY = Math.Min(
                        origins[i].Y + cells[i].Bounds.Height,
                        origins[j].Y + cells[j].Bounds.Height)
                        - Math.Max(origins[i].Y, origins[j].Y);
                    Assert.False(overlapX > 1 && overlapY > 1,
                        $"writing cells {i} and {j} overlap");
                }
            }

            var dir = Environment.GetEnvironmentVariable(
                "SHIGUANG_SCREENSHOT_DIR");
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                using var frame = window.CaptureRenderedFrame();
                Assert.NotNull(frame);
                frame.Save(Path.Combine(
                    dir, "report-phone-month-reload.png"));
            }

            window.Close();
        }, CancellationToken.None).GetAwaiter().GetResult();
    }

    // ---- narrow layout guard (390 / 360) ----

    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

    [HostedFact]
    public void Report_AtPhoneWidths_HeaderAndPeriodControlsFitScreen()
    {
        var (vm, _, _) = NewViewModelAsync(unlock: true).GetAwaiter().GetResult();
        vm.PrepareAsync().GetAwaiter().GetResult();
        vm.ShowMonthCommand.Execute(null);

        Session.Dispatch(() =>
        {
            foreach (var width in new[] { 390.0, 360.0 })
            {
                var view = new LocalReportView { DataContext = vm };
                var window = new Window { Width = width, Height = 844, Content = view };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                foreach (var name in new[]
                         {
                             "BackButton", "HideButton", "YearChip", "MonthChip",
                             "YearPicker", "MonthPicker", "PreviousButton", "NextButton",
                         })
                {
                    var control = view.GetVisualDescendants().OfType<Control>()
                        .Single(c => c.Name == name);
                    Assert.True(control.IsVisible, $"{name} hidden at {width}px");
                    var origin = control.TranslatePoint(new Point(0, 0), view)!.Value;
                    Assert.True(origin.X >= -0.5
                                && origin.X + control.Bounds.Width <= width + 0.5,
                        $"{name} overflows at {width}px: x={origin.X} w={control.Bounds.Width}");
                }

                window.Close();
            }
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
