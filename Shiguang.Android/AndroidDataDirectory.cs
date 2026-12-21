using System;
using System.IO;
using Android.Content;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Android;

/// <summary>
/// Resolves the Android data directory: the app-specific external
/// files directory (Android/data/com.shiguang.app/files/Shiguang),
/// visible in a file manager, as the user asked — instead of the
/// app-private internal directory. Runs the one-time migration from
/// the old private location and pins the result into
/// <see cref="StorageOptions.DataDirectoryOverride"/> before anything
/// opens the database. Idempotent; safe to call from both
/// Application.OnCreate and the reminder broadcast receiver.
/// Custody state files are unaffected: they stay in the private
/// no-backup directory.
/// </summary>
internal static class AndroidDataDirectory
{
    public static void ResolveAndPin(Context context)
    {
        if (StorageOptions.DataDirectoryOverride is not null)
        {
            return;
        }

        try
        {
            var externalFilesDir = context.GetExternalFilesDir(null)?.AbsolutePath;
            if (string.IsNullOrWhiteSpace(externalFilesDir))
            {
                EarlyLog.Mark(
                    context,
                    "data-dir: external files dir unavailable; staying on internal directory");
                StorageOptions.DataDirectoryOverride = StorageOptions.LegacyDataDirectory;
                return;
            }

            var target = Path.Combine(externalFilesDir, "Shiguang");
            StorageOptions.DataDirectoryOverride = DataDirectoryMigration.MigrateIfNeeded(
                StorageOptions.LegacyDataDirectory,
                target,
                line => EarlyLog.Mark(context, line));
            EarlyLog.Mark(
                context, $"data-dir: using {StorageOptions.DataDirectoryOverride}");
        }
        catch (Exception ex)
        {
            // Diagnostics/migration must never block startup; the
            // legacy formula still reaches the intact old data.
            EarlyLog.Mark(
                context,
                $"data-dir: resolve failed ({ex.GetType().Name}: {ex.Message}); "
                + "staying on internal directory");
            StorageOptions.DataDirectoryOverride = StorageOptions.LegacyDataDirectory;
        }
    }
}
