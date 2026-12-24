using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Shiguang.App.ViewModels;
using Shiguang.App.Views;
using Shiguang.Core.Accounting;
using Shiguang.Core.DiaryEncryption;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Core.Services;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Renders the beautified local report headless with the approved
/// mockup's own December 2026 figures (income ¥0 / expense ¥68 /
/// 21 entries / 14,200 words / 11 active days; year totals
/// 158 entries / 90,300 words / 89 active days / ¥443 / ¥190) so
/// mockup conformance can be eyeballed from actual frames.
/// Set SHIGUANG_SCREENSHOT_DIR to save PNGs; SHIGUANG_HOSTED_TESTS=1.
/// </summary>
public sealed class LocalReportRenderTests
{
    private static readonly HeadlessUnitTestSession Session =
        HeadlessUnitTestSession.StartNew(typeof(LongPressShellAppBuilder));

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

    [HostedFact]
    public void Report_RendersMonthYearPhoneAndEmpty()
    {
        var session = new DiaryEncryptionSession(new MemoryMetaStore());
        session.SetupAsync("correct horse battery staple", new VaultKdfParameters(
            MemorySizeKiB: 8192, Iterations: 1, DegreeOfParallelism: 1,
            Salt: new byte[VaultKdfParameters.SaltSizeBytes])).GetAwaiter().GetResult();
        var service = new AccountingService(new MemoryStore(), session);
        var snapshot = service.LoadAsync().GetAwaiter().GetResult();
        AccountingRecord Cat(string code) =>
            snapshot.Categories.Single(c => c.Payload.SemanticCode == code);
        var account = snapshot.Accounts[0];

        void Tx(string code, AccountingTxType type, long minor, string date)
        {
            service.SaveAsync(AccountingRecordKind.Transaction, null,
                new AccountingPayloadDto
                {
                    LedgerId = snapshot.DefaultLedger!.Id,
                    TxType = type,
                    AmountMinor = minor,
                    CategoryId = Cat(code).Id,
                    AccountId = account.Id,
                    OccurredOn = date,
                }).GetAwaiter().GetResult();
        }

        // December 2026 exactly as the mockup / user screenshot:
        // 18th food ¥10, 19th transport ¥18, 23rd food ¥20,
        // 24th shopping ¥20 → expense ¥68, food 44% / shopping 29%
        // / transport 27%, highest days 23rd+24th.
        Tx("food", AccountingTxType.Expense, 1_000, "2026-12-18");
        Tx("transport", AccountingTxType.Expense, 1_800, "2026-12-19");
        Tx("food", AccountingTxType.Expense, 2_000, "2026-12-23");
        Tx("shopping", AccountingTxType.Expense, 2_000, "2026-12-24");

        // Jan–Nov expense ¥375 in 61 transactions (year ¥443 / 65),
        // income Mar ¥50 / Jun ¥80 / Sep ¥60 (year ¥190 / 3).
        string[] codes = ["food", "shopping", "transport", "housing", "other_expense"];
        long[] monthExpenseYuan = [10, 15, 20, 25, 30, 35, 40, 45, 50, 45, 60];
        int[] monthTxCount = [6, 6, 6, 6, 6, 6, 5, 5, 5, 5, 5];
        for (var m = 1; m <= 11; m++)
        {
            var totalMinor = monthExpenseYuan[m - 1] * 100;
            var count = monthTxCount[m - 1];
            var each = totalMinor / count;
            for (var i = 0; i < count; i++)
            {
                var minor = i == count - 1 ? totalMinor - each * (count - 1) : each;
                Tx(codes[(m + i) % codes.Length], AccountingTxType.Expense,
                    minor, $"2026-{m:00}-{i + 2:00}");
            }
        }

        Tx("salary", AccountingTxType.Income, 5_000, "2026-03-15");
        Tx("salary", AccountingTxType.Income, 8_000, "2026-06-15");
        Tx("salary", AccountingTxType.Income, 6_000, "2026-09-15");

        var diary = new FakeDiaryRepository();
        // December: 21 entries, 11 active days, 14,200 words,
        // one 平静 tag (mockup dot matrix: 1 blue + 20 grey).
        var decWords = Enumerable.Repeat(676, 20).Append(680).ToList();
        var decIndex = 0;
        for (var day = 1; day <= 11; day++)
        {
            var entriesToday = day <= 10 ? 2 : 1;
            for (var i = 0; i < entriesToday; i++)
            {
                diary.Entries.Add(new DiaryEntry
                {
                    Title = $"十二月第{decIndex + 1}篇",
                    DiaryDate = new DateOnly(2026, 12, day),
                    WordCount = decWords[decIndex],
                    Mood = decIndex == 0 ? "平静" : null,
                    CreatedAt = new DateTimeOffset(2026, 12, day, 12, i, 0,
                        TimeSpan.Zero),
                });
                decIndex++;
            }
        }

        // Jan–Nov: 137 entries, 76,100 words, 78 active days,
        // moods 平静17 开心13 疲惫6 难过3 焦虑2 (year tagged 42).
        string?[] moodPlan =
        [
            .. Enumerable.Repeat<string?>("平静", 17),
            .. Enumerable.Repeat<string?>("开心", 13),
            .. Enumerable.Repeat<string?>("疲惫", 6),
            .. Enumerable.Repeat<string?>("难过", 3),
            .. Enumerable.Repeat<string?>("焦虑", 2),
        ];
        var otherIndex = 0;
        for (var m = 1; m <= 11; m++)
        {
            var count = m <= 5 ? 13 : 12;
            for (var i = 0; i < count; i++)
            {
                var day = i % 7 + 1 + (m == 1 && i == count - 1 ? 7 : 0);
                diary.Entries.Add(new DiaryEntry
                {
                    Title = $"{m}月日记{i + 1}",
                    DiaryDate = new DateOnly(2026, m, Math.Min(day, 28)),
                    WordCount = otherIndex == 0 ? 620 : 555,
                    Mood = otherIndex < moodPlan.Length
                        ? moodPlan[otherIndex]
                        : null,
                    CreatedAt = new DateTimeOffset(2026, m,
                        Math.Min(day, 28), 12, i % 60, 0, TimeSpan.Zero),
                });
                otherIndex++;
            }
        }

        Assert.Equal(158, diary.Entries.Count);
        Assert.Equal(90_300, diary.Entries.Sum(e => e.WordCount));

        var vm = new LocalReportViewModel(diary, service);
        vm.PrepareAsync("2026-12").GetAwaiter().GetResult();
        Assert.True(vm.IsMonth);
        Assert.Equal("¥0.00", vm.IncomeText);
        Assert.Equal("¥68.00", vm.ExpenseText);
        Assert.Equal("-¥68.00", vm.NetText);
        Assert.Equal(3, vm.CategoryBars.Count);
        Assert.Equal("44%", vm.CategoryBars[0].ShareText);
        Assert.Equal("29%", vm.CategoryBars[1].ShareText);
        Assert.Equal("27%", vm.CategoryBars[2].ShareText);
        Assert.Equal(21, vm.MoodDots.Count);
        Assert.Single(vm.MoodDots, d => d.IsTagged);
        Assert.Equal(4, vm.Insights.Count);
        Assert.Equal(31, vm.Points.Count);

        Session.Dispatch(() =>
        {
            var dir = Environment.GetEnvironmentVariable("SHIGUANG_SCREENSHOT_DIR");
            void Shot(Window window, string name)
            {
                var until = DateTime.UtcNow + TimeSpan.FromMilliseconds(400);
                while (DateTime.UtcNow < until)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }

                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    using var frame = window.CaptureRenderedFrame();
                    Assert.NotNull(frame);
                    frame.Save(Path.Combine(dir, name));
                }
            }

            var desktop = new Window
            {
                Width = 1440,
                Height = 2450,
                Content = new LocalReportView { DataContext = vm },
            };
            desktop.Show();
            Shot(desktop, "report-desktop-month.png");
            vm.ShowYearCommand.Execute(null);
            Assert.Equal(6, vm.YearStats.Count);
            Assert.Equal(365, vm.HeatCells.Count);
            Assert.Equal(12, vm.Points.Count);
            desktop.Height = 2950;
            Shot(desktop, "report-desktop-year.png");
            desktop.Close();

            vm.ShowMonthCommand.Execute(null);
            var phone = new Window
            {
                Width = 390,
                Height = 2650,
                Content = new LocalReportView { DataContext = vm },
            };
            phone.Show();
            Shot(phone, "report-phone-month.png");
            vm.ShowYearCommand.Execute(null);
            phone.Height = 3200;
            Shot(phone, "report-phone-year.png");
            phone.Close();

            // Whole-period empty state (2025-11: no data).
            vm.ShowMonthCommand.Execute(null);
            vm.Year = 2025;
            vm.Month = 11;
            Assert.True(vm.IsEmpty);
            var empty = new Window
            {
                Width = 1440,
                Height = 1000,
                Content = new LocalReportView { DataContext = vm },
            };
            empty.Show();
            Shot(empty, "report-desktop-empty.png");
            empty.Close();
            return Task.CompletedTask;
        }, CancellationToken.None).GetAwaiter().GetResult();
    }
}
