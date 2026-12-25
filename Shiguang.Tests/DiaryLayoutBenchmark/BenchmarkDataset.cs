using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.Entities;
using Shiguang.Core.Sync;

namespace Shiguang.Tests.DiaryLayoutBenchmark;

internal enum SampleDistribution
{
    Small100,
    Uniform10k,
    Dense5Year10k,
    SingleMonthBurst10k,
    MixedLength10k,
    WithAttachmentsSmall100,
    Stress100k,
}

internal sealed record SyntheticAttachment(
    Guid AttachmentId,
    string FileName,
    string ContentType,
    string Kind,
    byte[] PlainBytes,
    string ContentHash,
    long? SizeBytes = null);

internal sealed record SyntheticDiary(
    Guid Id,
    Guid BookId,
    string Title,
    string Body,
    DateOnly DiaryDate,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool IsDeleted,
    List<string> Tags,
    List<SyntheticAttachment> Attachments);

/// <summary>
/// Independent ground-truth oracle for verifying every benchmark scenario
/// without trusting the tested layout implementation's own output.
/// </summary>
internal sealed class ExpectedOracle
{
    private readonly Dictionary<Guid, SyntheticDiary> _entries = new();
    private readonly HashSet<Guid> _tombstones = new();

    public void Put(SyntheticDiary entry)
    {
        if (!_tombstones.Contains(entry.Id))
        {
            _entries[entry.Id] = entry;
        }
    }

    public void Tombstone(Guid id)
    {
        _tombstones.Add(id);
        _entries.Remove(id);
    }

    public IReadOnlyDictionary<Guid, SyntheticDiary> Entries => _entries;
    public IReadOnlySet<Guid> Tombstones => _tombstones;

    public void Verify(
        IReadOnlyDictionary<Guid, (string SemanticHash, string Body, DateOnly DiaryDate, bool IsDeleted, List<string> AttachmentHashes)> actual,
        IReadOnlySet<Guid> actualTombstones,
        Func<SyntheticDiary, string> computeSemanticHash,
        string scenarioLabel)
    {
        Assert.Equal(_tombstones.OrderBy(x => x), actualTombstones.OrderBy(x => x));
        Assert.Equal(_entries.Count, actual.Count);

        foreach (var (id, expected) in _entries)
        {
            Assert.True(actual.TryGetValue(id, out var got),
                $"[{scenarioLabel}] Missing entry {id:D}");
            var expectedHash = computeSemanticHash(expected);
            Assert.Equal(expectedHash, got.SemanticHash);
            Assert.Equal(expected.DiaryDate, got.DiaryDate);
            Assert.Equal(expected.IsDeleted, got.IsDeleted);
            Assert.Equal(expected.Body, got.Body);

            var expectedAtt = expected.Attachments.Select(a => a.ContentHash).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var gotAtt = got.AttachmentHashes.OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(expectedAtt, gotAtt);
        }
    }
}

internal static class BenchmarkDataset
{
    public const int DefaultSeed = 20261225;
    public static readonly DateOnly AnchorDate = new(2026, 12, 25);
    public static readonly Guid FixedBookId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static readonly string[] ChineseSyllables =
    [
        "今", "天", "风", "和", "日", "丽", "早", "上", "走", "过",
        "公", "园", "看", "见", "阳", "光", "穿", "过", "树", "叶",
        "写", "下", "一", "段", "平", "静", "的", "思", "绪", "记",
        "录", "生", "活", "里", "细", "微", "而", "真", "实", "的",
        "温", "度", "晚", "间", "读", "书", "喝", "茶", "听", "雨",
        "整", "理", "过", "往", "笔", "记", "感", "觉", "内", "心",
        "更", "加", "清", "澈", "愿", "未", "来", "依", "旧", "从",
        "容", "前", "行", "保", "留", "好", "奇", "与", "热", "爱",
    ];

    public static Guid NextGuid(Random rng)
    {
        Span<byte> bytes = stackalloc byte[16];
        rng.NextBytes(bytes);
        // Set RFC 4122 version 4 and variant bits for canonical lowercase D format.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    public static string GenerateChineseBody(Random rng, int targetChars)
    {
        var sb = new StringBuilder(targetChars);
        for (var i = 0; i < targetChars; i++)
        {
            sb.Append(ChineseSyllables[rng.Next(ChineseSyllables.Length)]);
            if ((i + 1) % 40 == 0 && i + 1 < targetChars)
            {
                sb.Append('。');
            }
        }

        return sb.ToString();
    }

    public static List<SyntheticDiary> Generate(SampleDistribution dist, int seed = DefaultSeed)
    {
        var rng = new Random(seed);
        return dist switch
        {
            SampleDistribution.Small100 => GenerateEntries(rng, count: 100, spanDays: 100, bodyChars: 1000, mixedLength: false, withAttachments: false),
            SampleDistribution.Uniform10k => GenerateEntries(rng, count: 10_000, spanDays: 10_000, bodyChars: 1000, mixedLength: false, withAttachments: false),
            SampleDistribution.Dense5Year10k => GenerateEntries(rng, count: 10_000, spanDays: 365 * 5, bodyChars: 1000, mixedLength: false, withAttachments: false),
            SampleDistribution.SingleMonthBurst10k => GenerateSingleMonth(rng, count: 10_000, new DateOnly(2026, 12, 1), 31, bodyChars: 1000),
            SampleDistribution.MixedLength10k => GenerateEntries(rng, count: 10_000, spanDays: 10_000, bodyChars: 1000, mixedLength: true, withAttachments: false),
            SampleDistribution.WithAttachmentsSmall100 => GenerateEntries(rng, count: 100, spanDays: 100, bodyChars: 800, mixedLength: false, withAttachments: true),
            SampleDistribution.Stress100k => GenerateEntries(rng, count: 100_000, spanDays: 10_000, bodyChars: 1000, mixedLength: false, withAttachments: false),
            _ => throw new ArgumentOutOfRangeException(nameof(dist), dist, null),
        };
    }

    private static List<SyntheticDiary> GenerateEntries(
        Random rng, int count, int spanDays, int bodyChars, bool mixedLength, bool withAttachments)
    {
        var list = new List<SyntheticDiary>(count);
        var startDate = AnchorDate.AddDays(-(spanDays - 1));
        for (var i = 0; i < count; i++)
        {
            var dayOffset = (int)((long)i * spanDays / count);
            var date = startDate.AddDays(dayOffset);
            var len = bodyChars;
            if (mixedLength)
            {
                var roll = rng.Next(100);
                len = roll < 40 ? 80 : roll < 90 ? 1000 : 10_000;
            }

            var ts = new DateTimeOffset(date.Year, date.Month, date.Day, 12, i % 60, 0, TimeSpan.Zero);
            var attachments = new List<SyntheticAttachment>();
            if (withAttachments && i % 5 == 0)
            {
                var attBytes = new byte[64 * 1024 + rng.Next(128 * 1024)];
                rng.NextBytes(attBytes);
                attachments.Add(new SyntheticAttachment(
                    NextGuid(rng),
                    $"photo-{i:D4}.bin",
                    "application/octet-stream",
                    "image",
                    attBytes,
                    SyncKeyDerivation.Sha256Hex(attBytes)));
            }

            list.Add(new SyntheticDiary(
                Id: NextGuid(rng),
                BookId: FixedBookId,
                Title: $"日记-{i:D6}-{date:yyyyMMdd}",
                Body: GenerateChineseBody(rng, len),
                DiaryDate: date,
                CreatedAt: ts,
                UpdatedAt: ts,
                IsDeleted: false,
                Tags: [$"tag-{i % 10}"],
                Attachments: attachments));
        }

        return list;
    }

    private static List<SyntheticDiary> GenerateSingleMonth(
        Random rng, int count, DateOnly monthStart, int daysInMonth, int bodyChars)
    {
        var list = new List<SyntheticDiary>(count);
        for (var i = 0; i < count; i++)
        {
            var date = monthStart.AddDays(i % daysInMonth);
            var ts = new DateTimeOffset(date.Year, date.Month, date.Day, i % 24, i % 60, i % 60, TimeSpan.Zero);
            list.Add(new SyntheticDiary(
                Id: NextGuid(rng),
                BookId: FixedBookId,
                Title: $"密集-{i:D6}-{date:yyyyMMdd}",
                Body: GenerateChineseBody(rng, bodyChars),
                DiaryDate: date,
                CreatedAt: ts,
                UpdatedAt: ts,
                IsDeleted: false,
                Tags: [$"burst-{i % 5}"],
                Attachments: []));
        }

        return list;
    }

    /// <summary>
    /// Crafts two UUIDs whose SHA-256(UTF-8 lowercase D)[0] &amp; 0x3F
    /// intentionally collide in the same bucket, and one in a different bucket.
    /// </summary>
    public static (Guid SameA, Guid SameB, Guid Different) CraftBucketIds()
    {
        var rng = new Random(DefaultSeed + 99);
        var byBucket = new Dictionary<int, Guid>();
        Guid? sameA = null, sameB = null, different = null;
        while (sameA is null || sameB is null || different is null)
        {
            var id = NextGuid(rng);
            var bucket = Bucket64(id);
            if (sameA is null)
            {
                if (byBucket.TryGetValue(bucket, out var existing))
                {
                    sameA = existing;
                    sameB = id;
                }
                else
                {
                    byBucket[bucket] = id;
                }
            }
            else if (different is null && bucket != Bucket64(sameA.Value))
            {
                different = id;
            }
        }

        return (sameA.Value, sameB.Value, different.Value);
    }

    public static int Bucket64(Guid id)
    {
        var bytes = Encoding.UTF8.GetBytes(id.ToString("D").ToLowerInvariant());
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return hash[0] & 0x3F;
    }
}
