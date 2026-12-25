using System.Globalization;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public sealed class AuthService(string connectionString)
{
    private readonly string _connectionString =
        !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));

    public async Task<UserAccount?> AuthenticateAsync(
        string username,
        string password,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, Username, PasswordHash, Role, IsActive, CreatedAt
            FROM Users
            WHERE Username = $username;
            """;
        command.Parameters.AddWithValue("$username", username.Trim());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var isActive = reader.GetInt32(4) == 1;
        var hash = reader.GetString(2);
        if (!isActive || !PasswordHasher.Verify(password, hash))
        {
            return null;
        }

        return new UserAccount(
            Id: reader.GetInt64(0),
            Username: reader.GetString(1),
            Role: Enum.Parse<UserRole>(reader.GetString(3), ignoreCase: true),
            IsActive: true,
            CreatedAt: reader.GetString(5));
    }

    public async Task<IReadOnlyList<UserAccount>> ListUsersAsync(CancellationToken cancellationToken = default)
    {
        var results = new List<UserAccount>();
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Username, Role, IsActive, CreatedAt FROM Users ORDER BY Id ASC;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new UserAccount(
                reader.GetInt64(0),
                reader.GetString(1),
                Enum.Parse<UserRole>(reader.GetString(2), ignoreCase: true),
                reader.GetInt32(3) == 1,
                reader.GetString(4)));
        }

        return results;
    }

    public async Task<UserAccount> CreateUserAsync(
        string username,
        string password,
        UserRole role,
        long actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        if (string.IsNullOrEmpty(password) || password.Length < 8)
        {
            throw new ArgumentException("Password must contain at least 8 characters.", nameof(password));
        }

        var trimmed = username.Trim();
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        long id;
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO Users (Username, PasswordHash, Role, IsActive, CreatedAt)
                VALUES ($username, $hash, $role, 1, $createdAt);
                SELECT last_insert_rowid();
                """;
            insert.Parameters.AddWithValue("$username", trimmed);
            insert.Parameters.AddWithValue("$hash", PasswordHasher.Hash(password));
            insert.Parameters.AddWithValue("$role", role.ToString());
            insert.Parameters.AddWithValue("$createdAt", now);
            id = Convert.ToInt64(
                await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }

        await WriteAuditAsync(connection, transaction, actorUserId, "USER_CREATE",
            $"Created user '{trimmed}' with role {role}.", now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return new UserAccount(id, trimmed, role, true, now);
    }

    public async Task SetUserActiveAsync(
        long userId,
        bool isActive,
        long actorUserId,
        CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE Users SET IsActive = $active WHERE Id = $id;";
            update.Parameters.AddWithValue("$active", isActive ? 1 : 0);
            update.Parameters.AddWithValue("$id", userId);
            var rows = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rows != 1)
            {
                throw new KeyNotFoundException($"User {userId} was not found.");
            }
        }

        await WriteAuditAsync(connection, transaction, actorUserId, "USER_STATUS",
            $"Set user #{userId} IsActive={isActive}.", now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task ResetPasswordAsync(
        long userId,
        string newPassword,
        long actorUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 8)
        {
            throw new ArgumentException("Password must contain at least 8 characters.", nameof(newPassword));
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE Users SET PasswordHash = $hash WHERE Id = $id;";
            update.Parameters.AddWithValue("$hash", PasswordHasher.Hash(newPassword));
            update.Parameters.AddWithValue("$id", userId);
            var rows = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rows != 1)
            {
                throw new KeyNotFoundException($"User {userId} was not found.");
            }
        }

        await WriteAuditAsync(connection, transaction, actorUserId, "USER_PASSWORD_RESET",
            $"Reset password for user #{userId}.", now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task WriteAuditAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long userId,
        string action,
        string details,
        string createdAt,
        CancellationToken cancellationToken)
    {
        await using var audit = connection.CreateCommand();
        audit.Transaction = transaction;
        audit.CommandText = """
            INSERT INTO AuditLog (UserId, Action, Details, CreatedAt)
            VALUES ($userId, $action, $details, $createdAt);
            """;
        audit.Parameters.AddWithValue("$userId", userId);
        audit.Parameters.AddWithValue("$action", action);
        audit.Parameters.AddWithValue("$details", details);
        audit.Parameters.AddWithValue("$createdAt", createdAt);
        await audit.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
