namespace Shiguang.Core.Attachments;

/// <summary>
/// The coarse kinds a stored attachment falls into. Attachments share
/// one table and one directory layout regardless of kind (the
/// three-piece research rejected a per-type table split); the kind
/// only drives card presentation and future per-kind queries.
/// </summary>
public static class AttachmentKind
{
    public const string Image = "image";

    public const string File = "file";

    public const string Audio = "audio";

    /// <summary>Derives the kind from a MIME content type.</summary>
    public static string FromContentType(string? contentType)
    {
        if (!string.IsNullOrWhiteSpace(contentType))
        {
            if (contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return Image;
            }

            if (contentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase))
            {
                return Audio;
            }
        }

        return File;
    }
}
