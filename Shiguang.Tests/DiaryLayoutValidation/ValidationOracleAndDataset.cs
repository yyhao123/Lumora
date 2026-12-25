using System.Security.Cryptography;
using System.Text;
using Shiguang.Core.Sync;
using Shiguang.Tests.DiaryLayoutBenchmark;

namespace Shiguang.Tests.DiaryLayoutValidation;

/// <summary>
/// Independent ground-truth oracle built exclusively from input
/// operations. Verifies ID set, semantic hash, body, diaryDate,
/// soft-delete state, permanent-delete tombstones, and attachment hashes.
/// </summary>
internal sealed class ValidationOracle
{
    private readonly Dictionary<Guid, SyntheticDiary> _entries = new();
    private readonly HashSet<Guid> _tombstones = new();
    private readonly Dictionary<Guid, string> _expectedAuthors = new();

    public void RecordPut(SyntheticDiary entry, string? authorDeviceId = null)
    {
        if (!_tombstones.Contains(entry.Id))
        {
            _entries[entry.Id] = entry;
            if (authorDeviceId is not null)
            {
                _expectedAuthors[entry.Id] = authorDeviceId;
            }
        }
    }

    public void RecordTombstone(Guid id)
    {
        _tombstones.Add(id);
        _entries.Remove(id);
        _expectedAuthors.Remove(id);
    }

    public IReadOnlyDictionary<Guid, SyntheticDiary> Entries => _entries;
    public IReadOnlySet<Guid> Tombstones => _tombstones;

    public void Verify(
        IReadOnlyDictionary<Guid, (string SemanticHash, string Body, DateOnly DiaryDate, bool IsDeleted, List<string> AttachmentHashes)> actual,
        IReadOnlySet<Guid> actualTombstones,
        Func<SyntheticDiary, string> computeSemanticHash,
        string label,
        IReadOnlyDictionary<Guid, string>? actualAuthors = null)
    {
        Assert.Equal(_tombstones.OrderBy(x => x), actualTombstones.OrderBy(x => x));
        Assert.Equal(_entries.Count, actual.Count);

        foreach (var (id, expected) in _entries)
        {
            Assert.True(actual.TryGetValue(id, out var got), $"[{label}] Missing entry {id:D}");
            var expectedHash = computeSemanticHash(expected);
            Assert.Equal(expectedHash, got.SemanticHash);
            Assert.Equal(expected.DiaryDate, got.DiaryDate);
            Assert.Equal(expected.IsDeleted, got.IsDeleted);
            Assert.Equal(expected.Body, got.Body);

            var expAtt = expected.Attachments.Select(a => a.ContentHash).OrderBy(x => x, StringComparer.Ordinal).ToList();
            var gotAtt = got.AttachmentHashes.OrderBy(x => x, StringComparer.Ordinal).ToList();
            Assert.Equal(expAtt, gotAtt);

            if (actualAuthors is not null && _expectedAuthors.TryGetValue(id, out var expAuthor))
            {
                Assert.True(actualAuthors.TryGetValue(id, out var gotAuthor), $"[{label}] Missing author for {id:D}");
                Assert.Equal(expAuthor, gotAuthor);
            }
        }
    }

    public static string ComputeDatasetDigest(IReadOnlyList<SyntheticDiary> entries)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var e in entries.OrderBy(x => x.Id))
        {
            sha.AppendData(Encoding.UTF8.GetBytes($"{e.Id:D}|{e.DiaryDate:yyyy-MM-dd}|{e.Title}|{e.Body.Length}|{e.IsDeleted}\n"));
        }

        return Convert.ToHexStringLower(sha.GetHashAndReset())[..16];
    }
}
