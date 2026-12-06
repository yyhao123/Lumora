using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using Shiguang.Core.Platform;

namespace Shiguang.Android;

/// <summary>
/// Android implementation of <see cref="IExportFileService"/>: writes the
/// export into the public Download/ShiguangExports folder through
/// MediaStore (the same permission-free route EarlyLog uses for
/// Download/ShiguangLogs) and returns the user-facing path. On API &lt; 29
/// or any MediaStore failure it falls back to the app-specific external
/// files directory, mirroring where the diagnostics logs live.
/// </summary>
public sealed class AndroidExportFileService : IExportFileService
{
    public Task<string?> SaveTextFileAsync(string fileName, string content, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return Task.FromResult(SaveViaMediaStore(fileName, bytes) ?? SaveToExternalFiles(fileName, bytes));
    }

    private static string? SaveViaMediaStore(string fileName, byte[] bytes)
    {
        try
        {
            // MediaStore access to Downloads without permissions requires API 29+.
            if (Build.VERSION.SdkInt < BuildVersionCodes.Q)
            {
                return null;
            }

            var context = Application.Context;
            var values = new ContentValues();
            values.Put("_display_name", fileName);
            values.Put("mime_type", "text/markdown");
            values.Put("relative_path", "Download/ShiguangExports");
            var collection = MediaStore.Files.GetContentUri("external");
            if (collection is null)
            {
                return null;
            }

            var uri = context.ContentResolver?.Insert(collection, values);
            if (uri is null)
            {
                return null;
            }

            using var stream = context.ContentResolver?.OpenOutputStream(uri, "w");
            if (stream is null)
            {
                return null;
            }

            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
            return $"Download/ShiguangExports/{fileName}";
        }
        catch
        {
            return null;
        }
    }

    private static string? SaveToExternalFiles(string fileName, byte[] bytes)
    {
        try
        {
            var context = Application.Context;
            var dir = context.GetExternalFilesDir(null);
            if (dir is null)
            {
                return null;
            }

            var exportsDir = new Java.IO.File(dir, "exports");
            exportsDir.Mkdirs();
            var file = new Java.IO.File(exportsDir, fileName);
            using var stream = new Java.IO.FileOutputStream(file, append: false);
            stream.Write(bytes);
            stream.Flush();
            return file.AbsolutePath;
        }
        catch
        {
            return null;
        }
    }
}
