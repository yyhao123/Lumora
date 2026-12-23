using System.Globalization;
using Microsoft.Data.Sqlite;
using Shiguang.Core.Services;
using Shiguang.Core.Sync;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

/// <summary>
/// <see cref="ISettingsService"/> backed by the AppSettings key-value table
/// in the main Shiguang SQLite database (created by the v2 migration).
/// Values are stored as invariant-culture strings.
/// </summary>
public sealed class SqliteSettingsService : ISettingsService
{
    private readonly string _connectionString;

    public SqliteSettingsService(StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        SQLitePCL.Batteries_V2.Init();
        _connectionString = new SqliteConnectionStringBuilder { DataSource = options.DatabasePath }.ToString();
    }

    /// <summary>
    /// Synchronous, migration-free raw read for startup (2026-12-23
    /// black screen): BuildPackage runs on the UI thread before the
    /// first frame, and the old GetAsync().GetAwaiter().GetResult()
    /// there queued behind DatabaseMigrator's global gate + safety-net
    /// DDL, which busy-waits on the database write lock — the splash
    /// gave way to a pure black screen for minutes. This read opens
    /// read-only with a 2 s busy timeout and never migrates; any
    /// failure returns null and the caller falls back to defaults.
    /// </summary>
    public static string? TryGetRawSync(StorageOptions options, string key)
    {
        try
        {
            if (!File.Exists(options.DatabasePath))
            {
                return null;
            }

            SQLitePCL.Batteries_V2.Init();
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = options.DatabasePath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
                DefaultTimeout = 2,
            }.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM AppSettings WHERE Key = $key;";
            command.Parameters.AddWithValue("$key", key);
            return command.ExecuteScalar() as string;
        }
        catch
        {
            return null;
        }
    }

    public event EventHandler<string>? SettingsChanged;

    public async Task<T> GetAsync<T>(string key, T defaultValue, CancellationToken cancellationToken = default)
    {
        var raw = await GetRawAsync(key, cancellationToken).ConfigureAwait(false);
        return raw is null ? defaultValue : (T)ConvertFromString(raw, typeof(T));
    }

    public async Task SetAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        var raw = ConvertToString(value);

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO AppSettings (Key, Value)
            VALUES ($key, $value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", raw);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Sync journal: whitelisted settings sync one object per
        // key; anything else (PIN hash, nickname, reminders)
        // never leaves the device.
        if (SyncSettingWhitelist.IsWhitelisted(key))
        {
            await SyncJournal.MarkDirtyAsync(connection, null, SyncObjectType.Setting,
                key, "setting", cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        SettingsChanged?.Invoke(this, key);
    }

    private async Task<string?> GetRawAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM AppSettings WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result as string;
    }

    private async Task<SqliteConnection> OpenMigratedConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static string ConvertToString<T>(T value)
    {
        return value switch
        {
            null => string.Empty,
            string text => text,
            bool flag => flag.ToString(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty
        };
    }

    private static object ConvertFromString(string raw, Type targetType)
    {
        if (targetType == typeof(string))
        {
            return raw;
        }

        if (targetType == typeof(int))
        {
            return int.Parse(raw, CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(bool))
        {
            return bool.Parse(raw);
        }

        if (targetType == typeof(long))
        {
            return long.Parse(raw, CultureInfo.InvariantCulture);
        }

        if (targetType == typeof(double))
        {
            return double.Parse(raw, CultureInfo.InvariantCulture);
        }

        throw new NotSupportedException($"Settings values of type {targetType.Name} are not supported.");
    }
}
