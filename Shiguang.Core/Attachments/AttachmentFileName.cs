using System.Text;

namespace Shiguang.Core.Attachments;

/// <summary>
/// Filename handling for user-supplied attachment names. The user's
/// original name is kept for display (a contract PDF named by a
/// timestamp would be unacceptable), but it is never trusted as a
/// path: sanitization strips every directory component and every
/// character that is unsafe on any supported filesystem — path
/// traversal (<c>../</c>, absolute paths) is a hard security
/// boundary, pinned by tests.
/// </summary>
public static class AttachmentFileName
{
    /// <summary>Maximum length of a sanitized display/stored name.</summary>
    public const int MaxNameLength = 120;

    // Unsafe on at least one supported filesystem (Windows reserves
    // all of these; the set is applied on every platform so stored
    // names stay portable for the future WebDAV sync).
    private static readonly char[] ReservedChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string? PortableReference(string source)
    {
        var path = source.Replace('\\', '/');
        if (!path.StartsWith("attachments/", StringComparison.OrdinalIgnoreCase))
        {
            var absoluteLocal = path.StartsWith('/')
                || path.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                || (path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '/');
            var index = path.LastIndexOf("/attachments/", StringComparison.OrdinalIgnoreCase);
            if (!absoluteLocal || index < 0)
            {
                return null;
            }

            path = path[(index + 1)..];
        }

        var parts = path.Split('/');
        if (parts.Length != 3 || !Guid.TryParse(parts[1], out var id) || parts[2] is "" or "." or ".."
            || parts[2].IndexOfAny([':', '\0']) >= 0)
        {
            return null;
        }

        return $"attachments/{id:N}/{parts[2]}";
    }

    /// <summary>
    /// Reduces an arbitrary user-supplied name to a single safe file
    /// name: directory components removed, reserved/control
    /// characters replaced with <c>_</c>, leading dots stripped (no
    /// hidden files, no bare <c>..</c>), length capped while keeping
    /// the extension. Never returns an empty string.
    /// </summary>
    public static string Sanitize(string? originalFileName)
    {
        if (string.IsNullOrWhiteSpace(originalFileName))
        {
            return "file";
        }

        // Strip any directory portion, whichever separator the
        // source used (a content:// display name may contain either).
        var name = originalFileName.Replace('\\', '/');
        var lastSlash = name.LastIndexOf('/');
        if (lastSlash >= 0)
        {
            name = name[(lastSlash + 1)..];
        }

        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            builder.Append(ReservedChars.Contains(ch) || char.IsControl(ch) ? '_' : ch);
        }

        name = builder.ToString().Trim().TrimStart('.').Trim();
        if (name.Length == 0)
        {
            return "file";
        }

        if (name.Length > MaxNameLength)
        {
            var extension = Path.GetExtension(name);
            if (extension.Length > 0 && extension.Length < MaxNameLength)
            {
                name = name[..(MaxNameLength - extension.Length)] + extension;
            }
            else
            {
                name = name[..MaxNameLength];
            }
        }

        return name;
    }
}
