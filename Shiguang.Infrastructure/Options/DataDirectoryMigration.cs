namespace Shiguang.Infrastructure.Options;

/// <summary>
/// One-time move of the whole data directory from the app-private
/// location to the user-visible external location (Android:
/// Android/data/com.shiguang.app/files/Shiguang), run at process
/// start before anything opens the database.
///
/// Safety contract — the user's diary must never be the casualty:
/// <list type="bullet">
/// <item>Copy into a staging sibling directory first, verify file
/// count and total bytes against the source, then rename into
/// place. A crash or failure mid-copy leaves the source untouched
/// and no half-written database at the target.</item>
/// <item>Only after the verified copy is in place is the source
/// deleted. If that delete fails, a marker in the target makes the
/// next launch retry it.</item>
/// <item>If the target already holds a database, it wins and the
/// source is left alone (unless our marker proves the source is
/// the already-migrated original).</item>
/// <item>Any failure returns the legacy directory, so this launch
/// keeps working on the old data and the next launch retries.</item>
/// </list>
/// Custody state files (wrapped keys / credentials) are NOT in this
/// directory on Android — they stay in the app-private no-backup
/// directory — so nothing secret-bearing moves.
/// </summary>
public static class DataDirectoryMigration
{
    public const string MigratedMarkerFileName = ".migrated-from-internal";
    private const string DatabaseFileName = "shiguang.db";

    /// <summary>Returns the directory the app must use this launch.</summary>
    public static string MigrateIfNeeded(
        string legacyDirectory,
        string targetDirectory,
        Action<string>? log = null)
    {
        var legacy = Path.GetFullPath(legacyDirectory);
        var target = Path.GetFullPath(targetDirectory);
        if (string.Equals(legacy, target, StringComparison.Ordinal))
        {
            return target;
        }

        try
        {
            var legacyDb = Path.Combine(legacy, DatabaseFileName);
            var targetDb = Path.Combine(target, DatabaseFileName);
            var marker = Path.Combine(target, MigratedMarkerFileName);

            if (File.Exists(targetDb))
            {
                if (File.Exists(marker) && Directory.Exists(legacy))
                {
                    // A previous migration landed but could not delete
                    // the private original; finish that now.
                    TryDeleteDirectory(legacy, log);
                }
                else if (File.Exists(legacyDb))
                {
                    log?.Invoke(
                        "data-dir: both internal and external databases exist; "
                        + "using external, internal left untouched");
                }

                return target;
            }

            if (!File.Exists(legacyDb))
            {
                // Fresh install (or factory reset): start at the target.
                Directory.CreateDirectory(target);
                return target;
            }

            var parent = Path.GetDirectoryName(target)
                ?? throw new InvalidOperationException("Target has no parent directory.");
            Directory.CreateDirectory(parent);
            var staging = Path.Combine(
                parent, $".Shiguang.migrating-{Guid.NewGuid():N}");
            try
            {
                var (sourceFiles, sourceBytes) = CopyTree(legacy, staging);
                var (copiedFiles, copiedBytes) = MeasureTree(staging);
                if (sourceFiles != copiedFiles || sourceBytes != copiedBytes
                    || !File.Exists(Path.Combine(staging, DatabaseFileName)))
                {
                    throw new IOException(
                        $"copy verification failed: source {sourceFiles} files/{sourceBytes} bytes, "
                        + $"copied {copiedFiles} files/{copiedBytes} bytes");
                }

                if (Directory.Exists(target))
                {
                    if (Directory.EnumerateFileSystemEntries(target).Any())
                    {
                        // Something non-database already sits at the
                        // target; keep it aside rather than deleting.
                        var aside = $"{target}.pre-migration-{DateTime.Now:yyyyMMddHHmmss}";
                        Directory.Move(target, aside);
                        log?.Invoke($"data-dir: existing target moved aside to {aside}");
                    }
                    else
                    {
                        Directory.Delete(target);
                    }
                }

                Directory.Move(staging, target);
            }
            finally
            {
                if (Directory.Exists(staging))
                {
                    TryDeleteDirectory(staging, log);
                }
            }

            File.WriteAllText(
                marker,
                $"migrated from internal storage at {DateTimeOffset.Now:O}\n");
            log?.Invoke($"data-dir: migrated {legacy} -> {target}");
            TryDeleteDirectory(legacy, log);
            return target;
        }
        catch (Exception ex)
        {
            // Never lose the launch over the move: keep using the
            // private directory, which still holds the intact data.
            log?.Invoke(
                $"data-dir: migration failed ({ex.GetType().Name}: {ex.Message}); "
                + "staying on internal directory this launch");
            return legacy;
        }
    }

    private static (int Files, long Bytes) CopyTree(string source, string destination)
    {
        var files = 0;
        long bytes = 0;
        foreach (var directory in Directory.EnumerateDirectories(
                     source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(
                Path.Combine(destination, Path.GetRelativePath(source, directory)));
        }

        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(
                     source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
            files++;
            bytes += new FileInfo(file).Length;
        }

        return (files, bytes);
    }

    private static (int Files, long Bytes) MeasureTree(string root)
    {
        var files = 0;
        long bytes = 0;
        foreach (var file in Directory.EnumerateFiles(
                     root, "*", SearchOption.AllDirectories))
        {
            files++;
            bytes += new FileInfo(file).Length;
        }

        return (files, bytes);
    }

    private static void TryDeleteDirectory(string directory, Action<string>? log)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex)
        {
            log?.Invoke(
                $"data-dir: could not delete {directory} "
                + $"({ex.GetType().Name}: {ex.Message}); will retry next launch");
        }
    }
}
