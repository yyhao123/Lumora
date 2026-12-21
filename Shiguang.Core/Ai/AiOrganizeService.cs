using System.Net;
using System.Text;
using System.Text.Json;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;

namespace Shiguang.Core.Ai;

/// <summary>One entry offered to the organize feature, with its current metadata.</summary>
public sealed record AiOrganizeCandidate(
    DiaryEntry Entry,
    IReadOnlyList<string> ExistingTags);

/// <summary>
/// One AI suggestion for one entry. It is inert data until the user
/// approves its card — nothing in this type writes anything.
/// </summary>
public sealed record AiOrganizeSuggestion(
    Guid EntryId,
    DateOnly Date,
    string Title,
    IReadOnlyList<string> Tags,
    string? Category,
    string? Summary);

/// <summary>
/// 整理日记： the model only proposes tags / category / summary;
/// every write happens in <see cref="ApplyAsync"/>, which the UI
/// calls exclusively from a user-approved card. Rejection discards
/// the suggestion. Writes go through the existing repository paths,
/// so encryption and sync dirty-marking behave exactly like manual
/// edits. The vault never participates.
/// </summary>
public sealed class AiOrganizeService
{
    public const int MaxCandidates = 10;
    public const int MaxSnippetChars = 500;
    public const int MaxTagsPerEntry = 5;

    private readonly IDiaryRepository _diary;
    private readonly IDiaryTagRepository _tags;
    private readonly IDiaryCategoryRepository _categories;

    public AiOrganizeService(
        IDiaryRepository diary,
        IDiaryTagRepository tags,
        IDiaryCategoryRepository categories)
    {
        _diary = diary ?? throw new ArgumentNullException(nameof(diary));
        _tags = tags ?? throw new ArgumentNullException(nameof(tags));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
    }

    /// <summary>
    /// Picks the entries most in need of organizing: live, decryptable,
    /// missing tags or category first, newest first within each group.
    /// </summary>
    public static IReadOnlyList<AiOrganizeCandidate> PickCandidates(
        IReadOnlyList<DiaryEntry> entries,
        IReadOnlyDictionary<Guid, IReadOnlyList<string>> tagsByEntry,
        int maxCount = MaxCandidates)
    {
        return entries
            .Where(e => e.DeletedAt is null && !e.DecryptionFailed)
            .Select(e => new AiOrganizeCandidate(
                e,
                tagsByEntry.TryGetValue(e.Id, out var tags) ? tags : []))
            .OrderBy(c => c.ExistingTags.Count > 0 && c.Entry.CategoryId is not null)
            .ThenByDescending(c => c.Entry.DiaryDate)
            .ThenByDescending(c => c.Entry.CreatedAt)
            .Take(Math.Clamp(maxCount, 1, MaxCandidates))
            .ToList();
    }

    /// <summary>
    /// The exact L2 payload for one organize send (titles + truncated
    /// snippets), previewed and confirmed by the user before sending.
    /// </summary>
    public static AiSendPreview BuildPreview(
        IReadOnlyList<AiOrganizeCandidate> candidates,
        IReadOnlyList<string> existingCategories,
        IReadOnlyList<string> existingTags)
    {
        var text = new StringBuilder();
        text.AppendLine("[待整理日记 · 标题+片段已截断]");
        if (existingCategories.Count > 0)
        {
            text.AppendLine($"已有分类：{string.Join("、", existingCategories)}");
        }

        if (existingTags.Count > 0)
        {
            text.AppendLine($"已有标签：{string.Join("、", existingTags.Take(50))}");
        }

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            text.AppendLine(
                $"#{i} {candidate.Entry.DiaryDate:yyyy-MM-dd} "
                + $"{AiContextBuilder.DisplayTitle(candidate.Entry.Title)}");
            text.AppendLine(AiContextBuilder.Truncate(
                PlainText(candidate.Entry.Content), MaxSnippetChars));
        }

        return new AiSendPreview(
            AiPrivacyLevel.L2Snippets,
            text.ToString().TrimEnd(),
            candidates.Select(c => new AiSource(
                c.Entry.Id, c.Entry.DiaryDate,
                AiContextBuilder.DisplayTitle(c.Entry.Title))).ToList(),
            ["organize_candidates"],
            candidates.Count,
            candidates.Count,
            0);
    }

    /// <summary>
    /// Parses the model's JSON answer into inert suggestions. Tolerant
    /// of code fences / surrounding prose; strict about shape: unknown
    /// indexes and empty suggestions are dropped, tags are trimmed,
    /// de-duplicated and capped.
    /// </summary>
    public static IReadOnlyList<AiOrganizeSuggestion> ParseSuggestions(
        string modelAnswer, IReadOnlyList<AiOrganizeCandidate> candidates)
    {
        var json = ExtractJsonObject(modelAnswer);
        if (json is null)
        {
            return [];
        }

        AiOrganizeResponseDto? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize(
                json, AiJsonContext.Default.AiOrganizeResponseDto);
        }
        catch (JsonException)
        {
            return [];
        }

        var suggestions = new List<AiOrganizeSuggestion>();
        var seen = new HashSet<int>();
        foreach (var dto in parsed?.Suggestions ?? [])
        {
            if (dto.Index < 0 || dto.Index >= candidates.Count
                || !seen.Add(dto.Index))
            {
                continue;
            }

            var tags = (dto.Tags ?? [])
                .Select(t => t.Trim().TrimStart('#'))
                .Where(t => t.Length is > 0 and <= 20)
                .Distinct(StringComparer.Ordinal)
                .Take(MaxTagsPerEntry)
                .ToList();
            var category = string.IsNullOrWhiteSpace(dto.Category)
                ? null
                : dto.Category.Trim();
            if (category is { Length: > 20 })
            {
                category = category[..20];
            }

            var summary = string.IsNullOrWhiteSpace(dto.Summary)
                ? null
                : AiContextBuilder.Truncate(dto.Summary, 120);
            if (tags.Count == 0 && category is null && summary is null)
            {
                continue;
            }

            var candidate = candidates[dto.Index];
            suggestions.Add(new AiOrganizeSuggestion(
                candidate.Entry.Id,
                candidate.Entry.DiaryDate,
                AiContextBuilder.DisplayTitle(candidate.Entry.Title),
                tags,
                category,
                summary));
        }

        return suggestions;
    }

    /// <summary>
    /// Applies ONE user-approved suggestion. Tags are assigned (created
    /// if new), the category is set (created if new), and the summary
    /// is prepended as a quote block — each through the normal
    /// repository path, so the entry is re-encrypted and dirty-marked
    /// for sync exactly like a manual edit. Returns false when the
    /// entry no longer exists / is deleted.
    /// </summary>
    public async Task<bool> ApplyAsync(
        AiOrganizeSuggestion suggestion,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(suggestion);
        var entry = await _diary.GetByIdAsync(suggestion.EntryId, cancellationToken)
            .ConfigureAwait(false);
        if (entry is null || entry.DeletedAt is not null || entry.DecryptionFailed)
        {
            return false;
        }

        foreach (var tagName in suggestion.Tags)
        {
            var tag = await _tags.GetOrCreateAsync(tagName, cancellationToken)
                .ConfigureAwait(false);
            await _tags.AssignAsync(entry.Id, tag.Id, cancellationToken)
                .ConfigureAwait(false);
        }

        if (suggestion.Category is { } categoryName)
        {
            var existing = await _categories.ListAsync(cancellationToken)
                .ConfigureAwait(false);
            var category = existing.FirstOrDefault(c =>
                string.Equals(c.Name, categoryName, StringComparison.Ordinal))
                ?? await _categories.CreateAsync(categoryName, cancellationToken)
                    .ConfigureAwait(false);
            if (entry.CategoryId != category.Id)
            {
                entry.CategoryId = category.Id;
                await _diary.UpdateMetadataAsync(entry, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        if (suggestion.Summary is { } summary
            && !HasSummaryBlock(entry.Content))
        {
            entry.Content = entry.EditorMode == EntryEditorMode.Markdown
                ? $"> 摘要：{summary}\n\n{entry.Content}"
                : $"<blockquote>摘要：{WebUtility.HtmlEncode(summary)}</blockquote>{entry.Content}";
            entry.UpdatedAt = DateTimeOffset.UtcNow;
            await _diary.SaveAsync(entry, cancellationToken).ConfigureAwait(false);
        }

        return true;
    }

    internal static bool HasSummaryBlock(string content)
    {
        var head = content.TrimStart();
        return head.StartsWith("> 摘要", StringComparison.Ordinal)
            || head.StartsWith(">摘要", StringComparison.Ordinal)
            || head.StartsWith("<blockquote>摘要", StringComparison.Ordinal);
    }

    private static string PlainText(string content)
    {
        // Snippets for the model: strip the common Markdown/HTML
        // decoration so truncation spends characters on words.
        var text = content;
        if (text.Contains('<'))
        {
            var builder = new StringBuilder(text.Length);
            var inTag = false;
            foreach (var ch in text)
            {
                if (ch == '<') inTag = true;
                else if (ch == '>') inTag = false;
                else if (!inTag) builder.Append(ch);
            }

            text = WebUtility.HtmlDecode(builder.ToString());
        }

        return text.Replace("#", " ").Replace("*", " ").Replace("`", " ");
    }

    private static string? ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }
}
