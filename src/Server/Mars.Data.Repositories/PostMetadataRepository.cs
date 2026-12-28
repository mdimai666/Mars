using System.Text.Json;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

public sealed class PostMetadataRepository(NpgsqlDataSource source)
{
    private static readonly Dictionary<Type, string> _queryModels = new()
    {
        [typeof(PostStatusQueryModel)] = "post_status",
        [typeof(PostTypePresentationQueryModel)] = "post_type_presentation",
        [typeof(PostFieldQueryModel)] = "post_field",
        [typeof(NonPostFieldQueryModel)] = "non_post_field",
        [typeof(PostValueQueryModel)] = "post_value",
        [typeof(PostCategoryValueQueryModel)] = "post_category_value",
        [typeof(MetaSequenceQueryModel)] = "meta_sequence",
    };

    public async Task<IQueryable?> ReadQueryModelAsync(Type type, CancellationToken cancellationToken)
    {
        if (!_queryModels.TryGetValue(type, out var sourceKey)) return null;

        await using var command = source.CreateCommand("SELECT value::text FROM cms.read_metadata_for_query($1) AS value", sourceKey);
        var rows = await CmsSql.ReadAsync(command, row => JsonSerializer.Deserialize(row.GetString(0), type, CmsMetaJson.Options)!,
            cancellationToken);
        var items = Array.CreateInstance(type, rows.Length);
        rows.CopyTo(items, 0);
        return items.AsQueryable();
    }

    public sealed record BackReference(Guid FromPostId, Guid ToPostId);

    public async Task<BackReference[]> ReadBackReferencesAsync(Guid fieldId, Guid[] targetIds, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("SELECT post_id, target_id FROM cms.read_post_back_references($1, $2)",
            fieldId, targetIds);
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
            ? new(source.ScalarAsync<bool>("SELECT cms.post_or_category_value_occupied($1, $2, $3, $4::jsonb, $5::uuid)",
                cancellationToken, category, fieldId, (int)type, JsonSerializer.Serialize(value, CmsMetaJson.Options), excludeOwnerId))
            : ValueTask.FromResult(false);
    }
}
