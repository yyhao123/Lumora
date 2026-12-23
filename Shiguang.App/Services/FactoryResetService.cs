using Microsoft.Data.Sqlite;
using Shiguang.App.Diagnostics;
using Shiguang.Core.Platform;
using Shiguang.Core.Ai;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.App.Services;

/// <summary>Outcome of one factory-reset wipe.</summary>
public sealed record FactoryResetResult(
    bool CustodyCleared,
    IReadOnlyList<string> RemainingPaths)
{
    /// <summary>True when everything local is gone now.</summary>
    public bool CompletedNow => CustodyCleared && RemainingPaths.Count == 0;

    /// <summary>
    /// True when some paths could not be deleted in this process (open
    /// handles on Windows) and the pending marker was left behind so the
    /// next launch wipes them before anything opens the database.
    /// </summary>
    public bool PendingNextLaunch => RemainingPaths.Count > 0;
}

/// <summary>
/// 恢复出厂： erase everything this device holds — diary, accounting,
/// vault, reader library, attachments, settings, PIN, remembered
/// unlock, WebDAV credentials and sync state — and return the next
/// launch to the first-run wizard. The server-side sync library is
/// deliberately untouched: reconnecting the same WebDAV account pulls
/// it back, which the confirmation copy states plainly.
/// </summary>
public interface IFactoryResetService
{
    Task<FactoryResetResult> ResetAsync(CancellationToken cancellationToken = default);
}

public sealed class FactoryResetService : IFactoryResetService
{
    /// <summary>
    /// Marker left in the data directory while a wipe is in flight. It
    /// is written first, so a crash or a locked file mid-wipe resumes
    /// on the next launch instead of leaving a half-erased install
    /// that still opens.
    /// </summary>
    public const string PendingMarkerFileName = "factory-reset.pending";

    private readonly string _dataDirectory;
    private readonly IDiaryKeyCustodyService _diaryKeyCustody;
    private readonly IWebDavCredentialCustodyService _webDavCustody;
    private readonly INotificationService? _notifications;
    private readonly IAiCredentialCustodyService? _aiCustody;

    public FactoryResetService(
        StorageOptions storage,
        IDiaryKeyCustodyService diaryKeyCustody,
        IWebDavCredentialCustodyService webDavCustody,
        INotificationService? notifications = null,
        IAiCredentialCustodyService? aiCustody = null)
    {
        _dataDirectory = storage.DataDirectory;
        _diaryKeyCustody = diaryKeyCustody;
        _webDavCustody = webDavCustody;
        _notifications = notifications;
        _aiCustody = aiCustody;
    }

    public async Task<FactoryResetResult> ResetAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_dataDirectory);
        var markerPath = Path.Combine(_dataDirectory, PendingMarkerFileName);
        await File.WriteAllTextAsync(markerPath, "factory reset in progress", cancellationToken)
            .ConfigureAwait(false);

        // Disarm reminder alarms first: after the wipe there is no
        // book left for a 21:00 writing reminder to talk about.
        try
        {
            _notifications?.UpdateReminderAlarms([]);
        }
        catch (Exception ex)
        {
            CrashLog.WriteCrash("FactoryResetService.DisarmReminders", ex);
        }

        // Platform custody lives partly outside the data directory
        // (Android Keystore alias + no-backup state file, macOS
        // Keychain item), so it must be cleared through the custody
        // services, not by deleting files. A failure here is reported,
        // never silently downgraded: the wrapped-key state files are
        // still wiped with the directory below, so nothing can unwrap
        // afterwards, but an orphaned platform key may remain until
        // the next enable overwrites it.
        var custodyCleared = true;
        try
        {
            custodyCleared &= await _diaryKeyCustody.ClearAsync(cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            custodyCleared = false;
            CrashLog.WriteCrash("FactoryResetService.ClearDiaryCustody", ex);
        }

        try
        {
            custodyCleared &= await _webDavCustody.ClearAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            custodyCleared = false;
            CrashLog.WriteCrash("FactoryResetService.ClearWebDavCustody", ex);
        }

        if (_aiCustody is not null)
        {
            try
            {
                custodyCleared &= await _aiCustody.ClearAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                custodyCleared = false;
                CrashLog.WriteCrash("FactoryResetService.ClearAiCustody", ex);
            }
        }

        // Release pooled SQLite connections so the database file can
        // actually be deleted on Windows.
        SqliteConnection.ClearAllPools();

        var remaining = WipeDirectoryContents(_dataDirectory, keepFileName: PendingMarkerFileName);
        if (remaining.Count == 0)
        {
            TryDeleteFile(markerPath);
        }

        CrashLog.Step(
            $"factory-reset: custodyCleared={custodyCleared} remaining={remaining.Count}");
        return new FactoryResetResult(custodyCleared, remaining);
    }

    /// <summary>
    /// Boot-time resume: when a previous wipe left the pending marker,
    /// finish erasing the data directory before localization, DI or
    /// any database open. Returns true when a pending wipe ran.
    /// </summary>
    public static bool WipePendingIfAny(string dataDirectory)
    {
        var markerPath = Path.Combine(dataDirectory, PendingMarkerFileName);
        if (!File.Exists(markerPath))
        {
            return false;
        }

        var remaining = WipeDirectoryContents(dataDirectory, keepFileName: PendingMarkerFileName);
        if (remaining.Count == 0)
        {
            TryDeleteFile(markerPath);
        }

        return true;
    }

    /// <summary>
    /// Deletes every file and subdirectory under
    /// <paramref name="directory"/> except <paramref name="keepFileName"/>
    /// at the top level. Files up to 32 MiB are zero-overwritten once
    /// before deletion (best effort — flash wear-leveling means this
    /// is hygiene, not a guarantee, and the copy never claims more).
    /// Returns the relative paths that could not be deleted.
    /// </summary>
    public static IReadOnlyList<string> WipeDirectoryContents(string directory, string? keepFileName = null)
    {
        var remaining = new List<string>();
        if (!Directory.Exists(directory))
        {
            return remaining;
        }

        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (string.Equals(file, Path.Combine(directory, "package-session.lock"), StringComparison.Ordinal))
            {
                continue;
            }

            if (keepFileName is not null
                && string.Equals(Path.GetFileName(file), keepFileName, StringComparison.Ordinal)
                && string.Equals(Path.GetDirectoryName(file), directory, StringComparison.Ordinal))
            {
                continue;
            }

            if (!TryWipeFile(file))
            {
                remaining.Add(Path.GetRelativePath(directory, file));
            }
        }

        // Bottom-up so parents are empty when their turn comes.
        foreach (var sub in Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                     .OrderByDescending(path => path.Length))
        {
            try
            {
                Directory.Delete(sub, recursive: false);
            }
            catch
            {
                // Non-empty (a file inside survived) or locked; the
                // surviving files are already in the remaining list.
            }
        }

        return remaining;
    }

    private static bool TryWipeFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.IsReadOnly)
            {
                info.IsReadOnly = false;
            }

            if (info.Length is > 0 and <= 32 * 1024 * 1024)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                var zeros = new byte[64 * 1024];
                var left = info.Length;
                while (left > 0)
                {
                    var chunk = (int)Math.Min(zeros.Length, left);
                    stream.Write(zeros, 0, chunk);
                    left -= chunk;
                }

                stream.Flush(flushToDisk: true);
            }

            File.Delete(path);
            return !File.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // A surviving marker only means the next launch wipes an
            // already-empty directory; harmless.
        }
    }
}
