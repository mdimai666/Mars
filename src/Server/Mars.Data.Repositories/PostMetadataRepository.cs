using System.Text.Json;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

public sealed class PostMetadataRepository(NpgsqlDataSource source, CmsUserContext context)
{
    public sealed record BackReference(Guid FromPostId, Guid ToPostId);

    public async Task<BackReference[]> ReadBackReferencesAsync(Guid fieldId, Guid[] targetIds, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("SELECT post_id, target_id FROM cms.read_post_back_references($1::jsonb, $2, $3)",
            context.Serialize(), fieldId, targetIds);
        return await CmsSql.ReadAsync(command, row => new BackReference(row.GetGuid(0), row.GetGuid(1)), cancellationToken);
    }

    public ValueTask<bool> IsOccupiedAsync(bool category, Guid fieldId, MetaFieldType type, object? value,
        Guid? excludeOwnerId, CancellationToken cancellationToken)
    {
        var supported = (type, value) switch
        {
            (MetaFieldType.String or MetaFieldType.Text, string) => true,
            (MetaFieldType.Int, int) => true,
            (MetaFieldType.Long, long) => true,
            (MetaFieldType.Float, double) => true,
            (MetaFieldType.Decimal, decimal) => true,
            (MetaFieldType.DateTime, DateTime) => true,
            _ => false,
        };
        return supported
            ? new(source.ScalarAsync<bool>("SELECT cms.post_or_category_value_occupied($1::jsonb, $2, $3, $4, $5::jsonb, $6::uuid)",
                cancellationToken, context.Serialize(), category, fieldId, (int)type, JsonSerializer.Serialize(value, CmsMetaJson.Options), excludeOwnerId))
            : ValueTask.FromResult(false);
    }
}
