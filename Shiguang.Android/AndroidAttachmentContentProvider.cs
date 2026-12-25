using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Database;
using Android.OS;
using Android.Provider;
using Shiguang.Core.Attachments;
using Shiguang.Core.Platform;
using AndroidUri = global::Android.Net.Uri;

namespace Shiguang.Android;

/// <summary>
/// Stage 2 external open for encrypted attachments: serves the
/// decrypted bytes from memory through a grant-protected
/// <c>content://</c> URI, so the system handler (PDF reader,
/// player, gallery) can read the attachment without any plaintext
/// temp file ever touching disk.
///
/// The provider is exported only so a URI grant can reach it;
/// every URI carries an unguessable random token registered at
/// tap time (15-minute expiry), and the intent additionally
/// carries FLAG_GRANT_READ_URI_PERMISSION for the chosen handler.
/// An unregistered/expired token, a locked diary, or damaged
/// ciphertext/metadata fails the read explicitly — ciphertext is
/// never served as if it were the file. If the process dies, the
/// registry dies with it and the URI stops working; the user
/// re-taps in the app.
/// </summary>
[ContentProvider(
    [Authority],
    Exported = true,
    GrantUriPermissions = true)]
public sealed class AndroidAttachmentContentProvider : ContentProvider
{
#if SHIGUANG_V4_CANDIDATE
    public const string Authority = "com.shiguang.app.v4test.attachments";
#else
    public const string Authority = "com.shiguang.app.attachments";
#endif

    private static readonly TimeSpan GrantLifetime = TimeSpan.FromMinutes(15);

    private static readonly ConcurrentDictionary<string, (EncryptedAttachmentOpenRequest Request, DateTimeOffset ExpiresAt)>
        Grants = new(StringComparer.Ordinal);

    /// <summary>Registers one open request and returns its content URI.</summary>
    public static AndroidUri Register(EncryptedAttachmentOpenRequest request)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (token, grant) in Grants)
        {
            if (grant.ExpiresAt <= now)
            {
                Grants.TryRemove(token, out _);
            }
        }

        var newToken = Guid.NewGuid().ToString("N");
        Grants[newToken] = (request, now + GrantLifetime);
        return AndroidUri.Parse(
            $"content://{Authority}/{newToken}/{AndroidUri.Encode(request.FileName)}")!;
    }

    private static EncryptedAttachmentOpenRequest? Resolve(AndroidUri? uri)
    {
        var token = uri?.PathSegments is { Count: > 0 } segments ? segments[0] : null;
        if (token is null || !Grants.TryGetValue(token, out var grant))
        {
            return null;
        }

        if (grant.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            Grants.TryRemove(token, out _);
            return null;
        }

        return grant.Request;
    }

    public override bool OnCreate() => true;

    public override string? GetType(AndroidUri uri) =>
        Resolve(uri)?.ContentType is { Length: > 0 } type
            ? type
            : "application/octet-stream";

    public override ICursor? Query(
        AndroidUri uri, string[]? projection, string? selection,
        string[]? selectionArgs, string? sortOrder)
    {
        var request = Resolve(uri)
            ?? throw new Java.IO.FileNotFoundException(
                "Attachment grant expired; open it again from Shiguang.");
        var cursor = new MatrixCursor(
            [OpenableColumns.DisplayName, OpenableColumns.Size]);
        cursor.AddRow(
            new Java.Lang.Object[]
            {
                request.FileName,
                Java.Lang.Long.ValueOf(request.PlaintextSizeBytes ?? -1),
            });
        return cursor;
    }

    public override ParcelFileDescriptor? OpenFile(AndroidUri uri, string mode)
    {
        var request = Resolve(uri)
            ?? throw new Java.IO.FileNotFoundException(
                "Attachment grant expired; open it again from Shiguang.");
        if (!string.Equals(mode, "r", StringComparison.Ordinal))
        {
            throw new Java.IO.FileNotFoundException("Attachment is read-only.");
        }

        var pipe = ParcelFileDescriptor.CreatePipe()
            ?? throw new Java.IO.IOException("Could not create a pipe for the attachment.");
        var readSide = pipe[0];
        var writeSide = pipe[1];
        _ = Task.Run(async () =>
        {
            try
            {
                // Decrypt + verify fully in memory first (chunk
                // tags, length and plaintext hash), then stream
                // the verified plaintext through the pipe. A lock
                // or tamper failure closes the pipe with no bytes
                // served as if they were the file.
                var plaintext = request.ReadPlaintextAsync is { } read
                    ? await read().ConfigureAwait(false)
                    : await ReadLegacyAsync(request).ConfigureAwait(false);

                using var output =
                    new ParcelFileDescriptor.AutoCloseOutputStream(writeSide);
                try
                {
                    output.Write(plaintext, 0, plaintext.Length);
                    output.Flush();
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plaintext);
                }
            }
            catch
            {
                // Best effort: closing the write side is the only
                // error signal a pipe read can carry.
                try
                {
                    writeSide.Close();
                }
                catch
                {
                    // Already closed by the stream above.
                }
            }
        });
        return readSide;
    }

    private static async Task<byte[]> ReadLegacyAsync(EncryptedAttachmentOpenRequest request)
    {
        var dek = request.Session.UnwrapAttachmentDek(
            request.AttachmentId, request.EntryId, request.WrappedDek);
        try
        {
            await using var ciphertext = File.OpenRead(request.CiphertextPath);
            return await AttachmentCrypto.DecryptToBytesAsync(ciphertext, dek).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
        }
    }

    public override AndroidUri? Insert(AndroidUri uri, ContentValues? values) =>
        throw new NotSupportedException("Attachments are read-only.");

    public override int Delete(AndroidUri uri, string? selection, string[]? selectionArgs) =>
        throw new NotSupportedException("Attachments are read-only.");

    public override int Update(
        AndroidUri uri, ContentValues? values, string? selection, string[]? selectionArgs) =>
        throw new NotSupportedException("Attachments are read-only.");
}
