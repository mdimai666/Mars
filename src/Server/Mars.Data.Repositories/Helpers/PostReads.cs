using System.Text.Json;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.OwnedTypes.MetaFields;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories.Helpers;

internal static class PostReads
{
    private static readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new CmsTimestampConverter(), new OwnedDefaultConverter() },
    };

    internal static async Task<PostEntity?> ReadAsync(MarsDbContext db, Guid? id, string? type, string? slug,
        bool detail, CancellationToken cancellationToken)
    {
        var json = await db.Database.SqlQuery<string?>($"""
            SELECT cms.read_post({id}::uuid, {type}::text, {slug}::text, {detail})::text AS "Value"
            """).SingleAsync(cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize<PostEntity>(json, _json);
    }

    internal static async Task<ReadRow?> ReadFormAsync(MarsDbContext db, Guid id, CancellationToken cancellationToken)
    {
        var json = await db.Database.SqlQuery<string?>($"""
            SELECT cms.read_post_form({id})::text AS "Value"
            """).SingleAsync(cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize<ReadRow>(json, _json);
    }

    internal static Task<Page> ListAsync(MarsDbContext db, ListPostQuery query, bool detail, CancellationToken cancellationToken)
        => ReadPageAsync(db, new
        {
            query.Type,
            Ids = query.Ids is { Count: > 0 } ? query.Ids : null,
            query.Search,
            query.Sort,
            query.Filters,
            query.CategoryId,
            query.FilterIncludeDescendantsCategories,
            query.IncludeCategory,
            query.IncludeTotalCount,
            query.MetaFields,
            query.Skip,
            query.Take,
            IncludeDetail = detail,
        }, query.MetaFields is { Count: > 0 }, cancellationToken);

    internal static Task<Page> ListAllAsync(MarsDbContext db, ListAllPostQuery query, bool detail, CancellationToken cancellationToken)
        => ReadPageAsync(db, new
        {
            query.Type,
            query.Ids,
            query.MetaFields,
            IncludeDetail = detail,
            IncludeTotalCount = false,
        }, query.MetaFields is { Count: > 0 }, cancellationToken);

    private static async Task<Page> ReadPageAsync(MarsDbContext db, object query, bool grid, CancellationToken cancellationToken)
    {
        var argument = JsonSerializer.Serialize(query, _json);
        var command = grid
            ? db.Database.SqlQuery<string>($"""SELECT cms.read_post_grid({argument}::jsonb)::text AS "Value" """)
            : db.Database.SqlQuery<string>($"""SELECT cms.list_posts({argument}::jsonb)::text AS "Value" """);
        var json = await command.SingleAsync(cancellationToken);
        return JsonSerializer.Deserialize<Page>(json, _json)!;
    }

    internal sealed record Page(ReadRow[] Items, int? Total, bool HasMore);

    internal sealed class ReadRow : PostEntity
    {
        public JsonElement TypeDefinition { get; init; }
        public ReadGridCell[]? GridColumns { get; init; }

        public PostSummary ToReadSummary()
            => this.ToSummary() with
            {
                GridCells = GridColumns?.Select(cell =>
                {
                    foreach (var value in cell.Values)
                        value.MetaField = cell.Field;
                    return new PostGridCell(cell.Field.ToDto(), cell.Values.Select(value => value.ToDetailDto()).ToArray(), cell.PostTitles);
                }).ToArray(),
            };
    }

    internal sealed record ReadGridCell(MetaFieldEntity Field, PostMetaValueEntity[] Values, string? PostTitles);

    // Owned defaults keep the catalog's PascalCase JSON property names.
    private sealed class OwnedDefaultConverter : JsonConverter<MetaFieldDefaultValue>
    {
        public override MetaFieldDefaultValue? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<MetaFieldDefaultValue>(ref reader, PostTypeDefinitions.OwnedJson);

        public override void Write(Utf8JsonWriter writer, MetaFieldDefaultValue value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value, PostTypeDefinitions.OwnedJson);
    }

    private sealed class CmsTimestampConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() switch
            {
                "-infinity" => DateTime.MinValue,
                "infinity" => DateTime.MaxValue,
                _ => reader.GetDateTime(),
            };

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }
}
