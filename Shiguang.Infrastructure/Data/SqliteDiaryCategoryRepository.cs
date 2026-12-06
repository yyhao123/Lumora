using Microsoft.Data.Sqlite;
using Shiguang.Core.Entities;
using Shiguang.Core.Repositories;
using Shiguang.Infrastructure.Options;

namespace Shiguang.Infrastructure.Data;

public sealed class SqliteDiaryCategoryRepository : IDiaryCategoryRepository
{
    private readonly string _connectionString;

    public SqliteDiaryCategoryRepository(StorageOptions options)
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

    public async Task<IReadOnlyList<DiaryCategory>> ListAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.Id, c.BookId, c.Name, c.SortOrder, c.CreatedAt,
                   (SELECT COUNT(*) FROM DiaryEntries e
                    WHERE e.CategoryId = c.Id AND e.DeletedAt IS NULL) AS EntryCount
            FROM DiaryCategories c
            ORDER BY c.SortOrder ASC, c.Name ASC;
            """;

        var categories = new List<DiaryCategory>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            categories.Add(new DiaryCategory
            {
                Id = Guid.Parse(reader.GetString(0)),
                BookId = Guid.Parse(reader.GetString(1)),
                Name = reader.GetString(2),
                SortOrder = reader.GetInt32(3),
                CreatedAt = DateTimeOffset.Parse(reader.GetString(4)),
                EntryCount = reader.GetInt32(5)
            });
        }

        return categories;
    }

    public async Task<DiaryCategory> CreateAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        var bookId = await DatabaseMigrator.GetOrCreateDefaultBookIdAsync(connection, cancellationToken).ConfigureAwait(false);

        int sortOrder;
        await using (var orderCommand = connection.CreateCommand())
        {
            orderCommand.CommandText = "SELECT COALESCE(MAX(SortOrder), -1) + 1 FROM DiaryCategories;";
            sortOrder = Convert.ToInt32(await orderCommand.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
        }

        var category = new DiaryCategory
        {
            BookId = Guid.Parse(bookId),
            Name = name.Trim(),
            SortOrder = sortOrder,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO DiaryCategories (Id, BookId, Name, SortOrder, CreatedAt)
            VALUES ($id, $bookId, $name, $sortOrder, $createdAt);
            """;
        command.Parameters.AddWithValue("$id", category.Id.ToString());
        command.Parameters.AddWithValue("$bookId", category.BookId.ToString());
        command.Parameters.AddWithValue("$name", category.Name);
        command.Parameters.AddWithValue("$sortOrder", category.SortOrder);
        command.Parameters.AddWithValue("$createdAt", category.CreatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return category;
    }

    public async Task RenameAsync(Guid id, string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE DiaryCategories SET Name = $name WHERE Id = $id;";
        command.Parameters.AddWithValue("$name", name.Trim());
        command.Parameters.AddWithValue("$id", id.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenMigratedConnectionAsync(cancellationToken).ConfigureAwait(false);

        // Entries are never deleted with their category: they fall back to
        // "uncategorized" (CategoryId = NULL), then the category row goes.
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var clear = connection.CreateCommand())
            {
                clear.Transaction = (SqliteTransaction)transaction;
                clear.CommandText = "UPDATE DiaryEntries SET CategoryId = NULL WHERE CategoryId = $id;";
                clear.Parameters.AddWithValue("$id", id.ToString());
                await clear.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = (SqliteTransaction)transaction;
                delete.CommandText = "DELETE FROM DiaryCategories WHERE Id = $id;";
                delete.Parameters.AddWithValue("$id", id.ToString());
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<SqliteConnection> OpenMigratedConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await DatabaseMigrator.EnsureMigratedAsync(connection, cancellationToken).ConfigureAwait(false);
        return connection;
    }
}
