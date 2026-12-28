using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class CmsSql
{
    public static NpgsqlCommand CreateCommand(this NpgsqlDataSource source, string sql, params object?[] arguments)
    {
        var command = source.CreateCommand(sql);
        foreach (var argument in arguments)
            command.Parameters.Add(new NpgsqlParameter { Value = argument ?? DBNull.Value });
        return command;
    }

    public static async Task<T> ScalarAsync<T>(this NpgsqlDataSource source, string sql, CancellationToken cancellationToken,
        params object?[] arguments)
    {
        await using var command = source.CreateCommand(sql, arguments);
        try
        {
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value is null or DBNull ? default! : (T)value;
        }
        catch (PostgresException error) when (IsAccessDenied(error))
        {
            throw new ForbiddenException(innerException: error);
        }
    }

    public static async Task<T[]> ReadAsync<T>(NpgsqlCommand command, Func<NpgsqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        await using var reader = await OpenReaderAsync(command, cancellationToken);
        var items = new List<T>();
        while (await reader.ReadAsync(cancellationToken))
            items.Add(map(reader));
        return items.ToArray();
    }

    public static async Task<ListDataResult<T>> ReadPageAsync<T>(NpgsqlCommand command, BasicListQuery query,
        Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        await using var reader = await OpenReaderAsync(command, cancellationToken);
        var items = new List<T>();
        int? total = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (query.IncludeTotalCount && total is null)
                total = reader.GetInt32(reader.FieldCount - 1);
            if (items.Count == query.Take)
                return new(items, true, total);

            items.Add(map(reader));
        }

        return items.Count == 0 ? ListDataResult<T>.Empty() : new(items, false, total);
    }

    private static async Task<NpgsqlDataReader> OpenReaderAsync(NpgsqlCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return await command.ExecuteReaderAsync(cancellationToken);
        }
        catch (PostgresException error) when (IsAccessDenied(error))
        {
            throw new ForbiddenException(innerException: error);
        }
    }

    private static bool IsAccessDenied(PostgresException error)
        => error.SqlState == PostgresErrorCodes.InsufficientPrivilege && error.ConstraintName == "cms_access";

    public static string Sort(string? sort, Func<string, string> column)
    {
        if (string.IsNullOrEmpty(sort))
            return "created_at DESC, id";

        var desc = sort.StartsWith('-');
        return column(sort.Split(',', 2)[0].TrimStart('-')) + (desc ? " DESC, id" : " ASC, id");
    }

    public static string? SearchPattern(string? search) => search is null ? null : $"%{search}%";

    public static string? ReadNullableString(this NpgsqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
