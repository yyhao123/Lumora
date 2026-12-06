using System;
using System.Text;
using Android.Content;
using Android.OS;
using Android.Provider;
using Java.IO;
using AndroidUri = Android.Net.Uri;

namespace Shiguang.Android;

/// <summary>
/// Pre-Avalonia startup markers, written with plain Android APIs only.
///
/// The v2 diagnostics (Shiguang.App.Diagnostics.CrashLog) can only start
/// writing once the Avalonia <c>App</c> object exists — that happens deep
/// inside <c>AvaloniaAndroidApplication.OnCreate</c>. If the process dies
/// before that (runtime init in MonoRuntimeProvider, Application
/// construction, Avalonia platform init inside base.OnCreate, native
/// library loading), v2 leaves no trace at all. This class exists to
/// bracket that blind spot: the first marker is the very first statement
/// of <see cref="AndroidApp.OnCreate"/> and of MainActivity.OnCreate,
/// written via Java.IO so it does not depend on any Shiguang/Avalonia
/// managed infrastructure beyond the runtime itself.
///
/// Every marker goes to two places:
/// <list type="bullet">
/// <item><c>early.log</c> (append) in the app-specific external files
/// directory — Android/data/com.shiguang.app/files/early.log.</item>
/// <item>A per-launch file <c>early-&lt;yyyyMMdd-HHmmss&gt;-&lt;pid&gt;.log</c>
/// in the public Downloads folder, under Download/ShiguangLogs/, written
/// through MediaStore so the phone's own file manager can open it
/// (Android 11+ blocks apps from browsing Android/data). All markers of
/// one process launch go into that launch's file.</item>
/// </list>
/// Crash dumps captured by AndroidEnvironment.UnhandledExceptionRaiser
/// are mirrored the same way (crash-&lt;stamp&gt;-&lt;pid&gt;.log), and on
/// each launch any crash.log / startup.log left in the external files
/// directory by a previous run is copied into Downloads
/// (prev-crash-&lt;stamp&gt;.log / prev-startup-&lt;stamp&gt;.log) before
/// base.OnCreate runs — so even a crash that happens later in startup
/// becomes retrievable from the phone on the next launch attempt.
///
/// Every method is best-effort and never throws.
/// </summary>
internal static class EarlyLog
{
    private static readonly object Gate = new();
    private static readonly string LaunchStamp =
        DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Process.MyPid();
    private static AndroidUri? _downloadsEarlyLogUri;
    private static bool _downloadsUnavailable;

    /// <summary>Appends one step marker to early.log (external files dir) and to this launch's Downloads file.</summary>
    public static void Mark(Context context, string step)
    {
        var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {step}";
        try
        {
            AppendToExternalFile(context, "early.log", line + "\n");
        }
        catch
        {
            // Diagnostics never throw.
        }

        try
        {
            AppendToDownloads(context, line + "\n");
        }
        catch
        {
            // Diagnostics never throw.
        }
    }

    /// <summary>Writes a full crash dump to the external files dir and mirrors it into Downloads.</summary>
    public static void WriteCrashDump(Context context, string source, Exception? exception)
    {
        var text =
            $"===== {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} crash ({source}) ====="
            + System.Environment.NewLine
            + (exception?.ToString() ?? "(no exception object)")
            + System.Environment.NewLine;
        var fileName = $"crash-{LaunchStamp}.log";
        try
        {
            AppendToExternalFile(context, fileName, text);
        }
        catch
        {
            // Diagnostics never throw.
        }

        try
        {
            WriteToDownloads(context, fileName, text);
        }
        catch
        {
            // Diagnostics never throw.
        }
    }

    /// <summary>
    /// Copies crash.log / startup.log left by previous runs in the external
    /// files directory into Downloads, so they can be retrieved from the
    /// phone even though Android/data itself is not browsable on-device.
    /// </summary>
    public static void CopyPreviousLogsToDownloads(Context context)
    {
        try
        {
            CopyPreviousLogToDownloads(context, "crash.log", $"prev-crash-{LaunchStamp}.log");
            CopyPreviousLogToDownloads(context, "startup.log", $"prev-startup-{LaunchStamp}.log");
        }
        catch
        {
            // Diagnostics never throw.
        }
    }

    private static void CopyPreviousLogToDownloads(Context context, string sourceName, string downloadsName)
    {
        var dir = context.GetExternalFilesDir(null);
        if (dir is null)
        {
            return;
        }

        var source = new File(dir, sourceName);
        if (!source.Exists() || source.Length() == 0)
        {
            return;
        }

        // Cap the copy so a runaway log cannot stall startup.
        const int maxBytes = 512 * 1024;
        var length = (int)Math.Min(source.Length(), maxBytes);
        var buffer = new byte[length];
        using var input = new FileInputStream(source);
        var read = 0;
        while (read < length)
        {
            var n = input.Read(buffer, read, length - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        if (read == 0)
        {
            return;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, read);
        if (read < source.Length())
        {
            text += $"\n[truncated: showing first {read} of {source.Length()} bytes]\n";
        }

        WriteToDownloads(context, downloadsName, text);
    }

    private static void AppendToExternalFile(Context context, string fileName, string text)
    {
        lock (Gate)
        {
            var dir = context.GetExternalFilesDir(null);
            if (dir is null)
            {
                return;
            }

            var file = new File(dir, fileName);
            using var stream = new FileOutputStream(file, append: true);
            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Flush();
        }
    }

    private static void AppendToDownloads(Context context, string text)
    {
        lock (Gate)
        {
            var uri = GetOrCreateDownloadsEarlyLogUri(context);
            if (uri is null)
            {
                return;
            }

            // "wa" = write + append; valid on API 29+ for files this app owns.
            using var stream = context.ContentResolver?.OpenOutputStream(uri, "wa");
            if (stream is null)
            {
                return;
            }

            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Flush();
        }
    }

    private static void WriteToDownloads(Context context, string displayName, string text)
    {
        lock (Gate)
        {
            var uri = CreateDownloadsFile(context, displayName);
            if (uri is null)
            {
                return;
            }

            using var stream = context.ContentResolver?.OpenOutputStream(uri, "w");
            if (stream is null)
            {
                return;
            }

            stream.Write(Encoding.UTF8.GetBytes(text));
            stream.Flush();
        }
    }

    private static AndroidUri? GetOrCreateDownloadsEarlyLogUri(Context context)
    {
        if (_downloadsUnavailable)
        {
            return null;
        }

        if (_downloadsEarlyLogUri is not null)
        {
            return _downloadsEarlyLogUri;
        }

        _downloadsEarlyLogUri = CreateDownloadsFile(context, $"early-{LaunchStamp}.log");
        if (_downloadsEarlyLogUri is null)
        {
            _downloadsUnavailable = true;
        }

        return _downloadsEarlyLogUri;
    }

    private static AndroidUri? CreateDownloadsFile(Context context, string displayName)
    {
        // MediaStore access to Downloads without permissions requires API 29+.
        if (Build.VERSION.SdkInt < BuildVersionCodes.Q)
        {
            return null;
        }

        // Column names are used literally to avoid binding-name surprises;
        // these are MediaStore.MediaColumns.DISPLAY_NAME / MIME_TYPE /
        // RELATIVE_PATH.
        var values = new ContentValues();
        values.Put("_display_name", displayName);
        values.Put("mime_type", "text/plain");
        values.Put("relative_path", "Download/ShiguangLogs");
        var collection = MediaStore.Files.GetContentUri("external");
        if (collection is null)
        {
            return null;
        }

        return context.ContentResolver?.Insert(collection, values);
    }
}
