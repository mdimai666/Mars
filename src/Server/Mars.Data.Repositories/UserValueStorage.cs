using System.Data;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Mars.Data.Repositories;

public sealed class UserValueStorage(MarsDbContext db)
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MetaValueDetailDto>>> ReadAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<MetaValueDetailDto>>();

        await using var local = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;
        var transaction = Transaction;
        var users = await db.Users.Where(user => userIds.Contains(user.Id))
            .Select(user => new { user.Id, user.UserTypeId }).ToListAsync(cancellationToken);
        var typeIds = users.Select(user => user.UserTypeId).Distinct().ToArray();
        var definitions = (await ReadFieldsAsync(typeIds, null, cancellationToken)).ToLookup(field => field.UserTypeId);
        var result = users.ToDictionary(user => user.Id, _ => new List<MetaValueDetailDto>());
        using var batch = new NpgsqlBatch(transaction.Connection, transaction);
        var projections = new List<Field[]>();

        foreach (var group in users.GroupBy(user => user.UserTypeId))
        {
            var ids = group.Select(user => user.Id).ToArray();
            var fields = definitions[group.Key].Select(field => new Field(field.ToDto())).ToArray();
            var scalar = fields.Where(field => !field.UsesTable).ToArray();
            if (scalar.Length != 0)
            {
                var columns = string.Join(", ", scalar.Select(field => $"{field.Name}_id, {field.Name}_index, {field.Name}"));
                Add(batch, $"SELECT user_id, {columns} FROM {UserTable(group.Key)} WHERE user_id = ANY($1)", Ids(ids));
                projections.Add(scalar);
            }
            foreach (var field in fields.Where(field => field.UsesTable))
            {
                var value = field.Definition.Type == MetaFieldType.SelectMany
                    ? $"ARRAY(SELECT variant_id FROM {field.Table}_choices WHERE value_id = item.id ORDER BY position)"
                    : "value";
                Add(batch, $"SELECT user_id, id, position, {value} FROM {field.Table} item WHERE user_id = ANY($1)",
                    Ids(ids));
                projections.Add([field]);
            }
        }

        if (projections.Count != 0)
        {
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            foreach (var projection in projections)
            {
                while (await reader.ReadAsync(cancellationToken))
                {
                    var items = result[reader.GetGuid(0)];
                    for (var i = 0; i < projection.Length; i++)
                    {
                        var ordinal = 1 + 3 * i;
                        if (!reader.IsDBNull(ordinal))
                            items.Add(projection[i].Read(reader, ordinal));
                    }
                }
                await reader.NextResultAsync(cancellationToken);
            }
        }

        if (local is not null)
            await local.CommitAsync(cancellationToken);
        return result.ToDictionary(item => item.Key, item => (IReadOnlyList<MetaValueDetailDto>)item.Value
            .OrderBy(value => value.MetaField.Order).ThenBy(value => value.MetaField.Id)
            .ThenBy(value => value.Index).ThenBy(value => value.Id).ToArray());
    }

    public async ValueTask<bool> IsOccupiedAsync(MetaFieldDto field, object? value, Guid? excludeOwnerId,
        CancellationToken cancellationToken)
    {
        if (!SupportsUniqueness(field.Type, value))
            return false;

        await using var local = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var ownerType = await db.NonPostMetaFields.Where(item => item.Id == field.Id)
            .Select(item => item.UserTypeId).SingleOrDefaultAsync(cancellationToken);
        var definitions = ownerType is Guid typeId ? await ReadFieldsAsync([typeId], field.Id, cancellationToken) : [];
        var occupied = false;
        if (definitions.SingleOrDefault() is { } definition && (MetaFieldType)definition.Type == field.Type)
        {
            var storage = new Field(definition.ToDto());
            var transaction = Transaction;
            var table = storage.UsesTable ? storage.Table : UserTable(ownerType!.Value);
            await using var command = new NpgsqlCommand($"""
                SELECT EXISTS (SELECT FROM {table} WHERE {storage.ValueColumn} = $1
                    AND user_id IS DISTINCT FROM $2)
                """, transaction.Connection, transaction);
            command.Parameters.Add(storage.Parameter(value));
            command.Parameters.Add(Id(excludeOwnerId));
            occupied = (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        if (local is not null)
            await local.CommitAsync(cancellationToken);
        return occupied;
    }

    /// <summary>Replaces all stored values within the transaction that writes the Identity user.</summary>
    public async Task ReplaceAsync(Guid userId, Guid typeId, IReadOnlyCollection<ModifyMetaValueDetailQuery> values,
        CancellationToken cancellationToken)
    {
        var transaction = Transaction;
        var definitions = await ReadFieldsAsync([typeId], null, cancellationToken, includeQueries: true);
        var fields = definitions.Select(field => new Field(field.ToDto())).ToDictionary(field => field.Definition.Id);
        if (values.Any(value => !fields.TryGetValue(value.MetaFieldId, out var field) || field.Definition.Type != value.MetaField.Type))
            throw Invalid("The meta field does not match the user's type.");

        await LockUserAsync(userId, typeId, cancellationToken);
        var submitted = values.Where(value => fields[value.MetaFieldId].Definition.Type != MetaFieldType.Query).ToArray();
        if (submitted.Any(value => value.Id == Guid.Empty) || submitted.Select(value => value.Id).Distinct().Count() != submitted.Length)
            throw Invalid("Each meta value must have a nonempty and distinct ID.");

        var byField = submitted.ToLookup(value => value.MetaFieldId);
        var storedFields = fields.Values.Where(field => field.Definition.Type != MetaFieldType.Query)
            .OrderBy(field => field.Definition.Id).ToArray();
        foreach (var field in storedFields)
        {
            var items = byField[field.Definition.Id];
            if (!field.Definition.IsMultiple && (items.Skip(1).Any() || items.Any(item => item.Index > 0)))
                throw Invalid("A single-value field can have only one item with a nonpositive index.", field.Definition.Key);
            if (!field.Definition.IsNullable && items.Any(item => item.GetValueSimple(field.Definition.Type) is null))
                throw Invalid("The meta field value is required.", field.Definition.Key);
        }

        var table = UserTable(typeId);
        if (submitted.Length != 0)
            await ValidateIdsAsync(table, userId, storedFields, submitted, cancellationToken);

        using var batch = new NpgsqlBatch(transaction.Connection, transaction);
        if (submitted.Length == 0)
        {
            Add(batch, $"DELETE FROM {table} WHERE user_id = $1", Id(userId));
        }
        else
        {
            var scalar = storedFields.Where(field => !field.UsesTable).ToArray();
            AddScalarUpsert(batch, table, userId, scalar, byField);
            foreach (var field in storedFields.Where(field => field.UsesTable))
            {
                Add(batch, $"DELETE FROM {field.Table} WHERE user_id = $1", Id(userId));
                foreach (var item in byField[field.Definition.Id])
                    AddItem(batch, field, userId, item);
            }
        }

        try
        {
            await batch.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException error) when (error.ConstraintName == "user_field_value_unique")
        {
            var key = Guid.TryParse(error.ColumnName, out var fieldId) ? fields.GetValueOrDefault(fieldId)?.Definition.Key : null;
            throw Invalid(error.MessageText, key);
        }
        catch (PostgresException error) when (error.SchemaName == "user_data" && error.SqlState is
            PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.NotNullViolation)
        {
            throw Invalid(error.SqlState == PostgresErrorCodes.UniqueViolation
                ? "This meta value ID belongs to another user."
                : "The meta value does not match its storage definition.");
        }
    }

    /// <summary>Removes the old extension before updating the user's type in the same transaction.</summary>
    public async Task RemoveForTypeChangeAsync(Guid userId, Guid oldTypeId, CancellationToken cancellationToken)
    {
        await LockUserAsync(userId, oldTypeId, cancellationToken);
        var transaction = Transaction;
        await using var command = new NpgsqlCommand($"DELETE FROM {UserTable(oldTypeId)} WHERE user_id = $1",
            transaction.Connection, transaction);
        command.Parameters.Add(Id(userId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<List<NonPostMetaFieldEntity>> ReadFieldsAsync(Guid[] typeIds, Guid? fieldId,
        CancellationToken cancellationToken, bool includeQueries = false)
    {
        if (typeIds.Length == 0)
            return [];

        var transaction = Transaction;
        // Hold the catalog rows while commands use their physical tables and columns.
        await using (var types = new NpgsqlCommand("SELECT id FROM core.user_types WHERE id = ANY($1) ORDER BY id FOR SHARE",
            transaction.Connection, transaction))
        {
            types.Parameters.Add(Ids(typeIds));
            await types.ExecuteNonQueryAsync(cancellationToken);
        }
        var ids = new List<Guid>();
        await using (var catalog = new NpgsqlCommand("""
            SELECT id FROM public.meta_fields
            WHERE user_type_id = ANY($1) AND ($2 IS NULL OR id = $2)
            ORDER BY id FOR SHARE
            """, transaction.Connection, transaction))
        {
            catalog.Parameters.Add(Ids(typeIds));
            catalog.Parameters.Add(Id(fieldId));
            await using var reader = await catalog.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(reader.GetGuid(0));
        }
        return await db.NonPostMetaFields.AsNoTracking()
            .Where(field => ids.Contains(field.Id) && (includeQueries || field.Type != EMetaFieldType.Query))
            .ToListAsync(cancellationToken);
    }

    private async Task LockUserAsync(Guid userId, Guid typeId, CancellationToken cancellationToken)
    {
        var transaction = Transaction;
        await using var command = new NpgsqlCommand("""
            SELECT id FROM core.users WHERE id = $1 AND user_type_id = $2 FOR UPDATE
            """, transaction.Connection, transaction);
        command.Parameters.Add(Id(userId));
        command.Parameters.Add(Id(typeId));
        if (await command.ExecuteScalarAsync(cancellationToken) is null)
            throw new ExpiredVersionTokenException("The user no longer belongs to the expected type.");
    }

    private async Task ValidateIdsAsync(string userTable, Guid userId, Field[] fields,
        ModifyMetaValueDetailQuery[] submitted, CancellationToken cancellationToken)
    {
        var requested = submitted.ToDictionary(value => value.Id, value => value.MetaFieldId);
        var ids = requested.Keys.ToArray();
        var transaction = Transaction;
        using var batch = new NpgsqlBatch(transaction.Connection, transaction);
        foreach (var field in fields)
        {
            var table = field.UsesTable ? field.Table : userTable;
            var column = field.UsesTable ? "id" : $"{field.Name}_id";
            Add(batch, $"SELECT user_id, {column} FROM {table} WHERE {column} = ANY($1)", Ids(ids));
        }
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        foreach (var field in fields)
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var existingOwner = reader.GetGuid(0);
                var requestedField = requested[reader.GetGuid(1)];
                if (requestedField == field.Definition.Id && existingOwner != userId)
                    throw Invalid("This meta value ID belongs to another user.", field.Definition.Key);
                if (requestedField != field.Definition.Id && existingOwner == userId)
                    throw Invalid("An existing meta value cannot be moved to a different field.", field.Definition.Key);
            }
            await reader.NextResultAsync(cancellationToken);
        }
    }

    private static void AddScalarUpsert(NpgsqlBatch batch, string table, Guid userId, Field[] fields,
        ILookup<Guid, ModifyMetaValueDetailQuery> values)
    {
        var columns = new List<string>();
        var parameters = new List<NpgsqlParameter> { Id(userId) };
        foreach (var field in fields)
        {
            var item = values[field.Definition.Id].SingleOrDefault();
            columns.AddRange([field.Name, $"{field.Name}_id", $"{field.Name}_index"]);
            parameters.AddRange([field.Parameter(item?.GetValueSimple(field.Definition.Type)), Id(item?.Id),
                Parameter(NpgsqlDbType.Integer, item?.Index)]);
        }

        var names = string.Join(", ", new[] { "user_id" }.Concat(columns));
        var placeholders = string.Join(", ", Enumerable.Range(1, parameters.Count).Select(index => $"${index}"));
        var conflict = columns.Count == 0
            ? "DO NOTHING"
            : "DO UPDATE SET " + string.Join(", ", columns.Select(column => $"{column} = EXCLUDED.{column}"));
        Add(batch, $"INSERT INTO {table} ({names}) VALUES ({placeholders}) ON CONFLICT (user_id) {conflict}",
            parameters.ToArray());
    }

    private static void AddItem(NpgsqlBatch batch, Field field, Guid userId, ModifyMetaValueDetailQuery item)
    {
        if (field.Definition.Type == MetaFieldType.SelectMany)
        {
            Add(batch, $"INSERT INTO {field.Table} (id, user_id, position) VALUES ($1, $2, $3)",
                Id(item.Id), Id(userId), Parameter(NpgsqlDbType.Integer, item.Index));
            if (item.VariantsIds.Length != 0)
                Add(batch, $"""
                    INSERT INTO {field.Table}_choices (value_id, position, variant_id)
                    SELECT $1, ordinal - 1, variant FROM unnest($2) WITH ORDINALITY AS choice(variant, ordinal)
                    """, Id(item.Id), Ids(item.VariantsIds));
        }
        else
        {
            Add(batch, $"INSERT INTO {field.Table} (id, user_id, position, value) VALUES ($1, $2, $3, $4)",
                Id(item.Id), Id(userId), Parameter(NpgsqlDbType.Integer, item.Index),
                field.Parameter(item.GetValueSimple(field.Definition.Type)));
        }
    }

    private NpgsqlTransaction Transaction => db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction
        ?? throw new InvalidOperationException("User storage writes require the active PostgreSQL transaction of MarsDbContext.");

    private static string UserTable(Guid typeId) => $"user_data.user_{typeId:N}";
    private static NpgsqlParameter Id(Guid? value) => Parameter(NpgsqlDbType.Uuid, value);
    private static NpgsqlParameter Ids(Guid[] values) => Parameter(NpgsqlDbType.Array | NpgsqlDbType.Uuid, values);
    private static NpgsqlParameter Parameter(NpgsqlDbType type, object? value) => new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };

    private static void Add(NpgsqlBatch batch, string sql, params NpgsqlParameter[] parameters)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var parameter in parameters)
            command.Parameters.Add(parameter);
        batch.BatchCommands.Add(command);
    }

    private static MarsValidationException Invalid(string message, string? key = null)
        => MarsValidationException.FromSingleError(key ?? "MetaValues", message);

    private static bool SupportsUniqueness(MetaFieldType type, object? value) => (type, value) switch
    {
        (MetaFieldType.String or MetaFieldType.Text, string { Length: > 0 }) => true,
        (MetaFieldType.Int, int) => true,
        (MetaFieldType.Long, long) => true,
        (MetaFieldType.Float, double) => true,
        (MetaFieldType.Decimal, decimal) => true,
        (MetaFieldType.DateTime, DateTime) => true,
        _ => false,
    };

    private sealed class Field(MetaFieldDto definition)
    {
        public MetaFieldDto Definition { get; } = definition;
        public string Name => $"field_{Definition.Id:N}";
        public string Table => $"user_data.{Name}";
        public bool UsesTable => Definition.IsMultiple || Definition.IsTypeRelation || Definition.Type == MetaFieldType.SelectMany;
        public string ValueColumn => UsesTable ? "value" : Name;

        public NpgsqlParameter Parameter(object? value) => UserValueStorage.Parameter(Definition.Type switch
        {
            MetaFieldType.Bool => NpgsqlDbType.Boolean,
            MetaFieldType.Int => NpgsqlDbType.Integer,
            MetaFieldType.Long => NpgsqlDbType.Bigint,
            MetaFieldType.Float => NpgsqlDbType.Double,
            MetaFieldType.Decimal => NpgsqlDbType.Numeric,
            MetaFieldType.DateTime => NpgsqlDbType.Timestamp,
            MetaFieldType.String => NpgsqlDbType.Varchar,
            MetaFieldType.Text => NpgsqlDbType.Text,
            MetaFieldType.Select or MetaFieldType.Relation or MetaFieldType.File or MetaFieldType.Image => NpgsqlDbType.Uuid,
            _ => throw new InvalidOperationException($"Unsupported stored meta field {Definition.Type}."),
        }, value is DateTime date ? DateTime.SpecifyKind(date, DateTimeKind.Unspecified) : value);

        public MetaValueDetailDto Read(NpgsqlDataReader reader, int ordinal)
        {
            var value = reader.IsDBNull(ordinal + 2) ? null : reader.GetValue(ordinal + 2);
            var variant = Definition.Type == MetaFieldType.Select ? (Guid?)value : null;
            return new()
            {
                Id = reader.GetGuid(ordinal),
                Index = reader.GetInt32(ordinal + 1),
                MetaField = Definition,
                Bool = value as bool?,
                Int = value as int?,
                Long = value as long?,
                Float = value as double?,
                Decimal = value as decimal?,
                DateTime = value as DateTime?,
                StringShort = Definition.Type == MetaFieldType.Select
                    ? Definition.Variants?.FirstOrDefault(item => item.Id == variant)?.Key
                    : Definition.Type == MetaFieldType.String ? (string?)value : null,
                StringText = Definition.Type == MetaFieldType.Text ? (string?)value : null,
                VariantId = variant,
                VariantsIds = value as Guid[] ?? [],
                ModelId = Definition.IsTypeRelation ? (Guid?)value : null,
            };
        }
    }
}
