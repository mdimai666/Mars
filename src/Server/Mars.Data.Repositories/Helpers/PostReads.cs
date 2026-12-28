using System.Text.Json;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Data.Repositories.Mappings;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostReads
{
    private static readonly JsonSerializerOptions _json = CmsMetaJson.Options;

    internal static async Task<ReadRow?> ReadAsync(NpgsqlDataSource source, string actor, Guid? id, string? type, string? slug,
        bool detail, CancellationToken cancellationToken)
    {
        var json = await source.ScalarAsync<string?>("""
            SELECT cms.read_post($1::jsonb, $2::uuid, $3::text, $4::text, $5)::text
            """, cancellationToken, actor, id, type, slug, detail);
        return json is null ? null : JsonSerializer.Deserialize<ReadRow>(json, _json);
    }

    internal static async Task<ReadRow?> ReadFormAsync(NpgsqlDataSource source, string actor, Guid id, CancellationToken cancellationToken)
    {
        var json = await source.ScalarAsync<string?>("""
            SELECT cms.read_post_form($1::jsonb, $2)::text
            """, cancellationToken, actor, id);
        return json is null ? null : JsonSerializer.Deserialize<ReadRow>(json, _json);
    }

    internal static Task<Page> ListAsync(NpgsqlDataSource source, string actor, ListPostQuery query, bool detail, CancellationToken cancellationToken)
        => ReadPageAsync(source, actor, new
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

    internal static Task<Page> ListAllAsync(NpgsqlDataSource source, string actor, ListAllPostQuery query, bool detail, CancellationToken cancellationToken)
        => ReadPageAsync(source, actor, new
        {
            query.Type,
            query.Ids,
            query.MetaFields,
            IncludeDetail = detail,
            IncludeTotalCount = false,
        }, query.MetaFields is { Count: > 0 }, cancellationToken);

    private static async Task<Page> ReadPageAsync(NpgsqlDataSource source, string actor, object query, bool grid, CancellationToken cancellationToken)
    {
        var argument = JsonSerializer.Serialize(query, _json);
        var sql = grid
            ? "SELECT cms.read_post_grid($1::jsonb, $2::jsonb)::text"
            : "SELECT cms.list_posts($1::jsonb, $2::jsonb)::text";
        var json = await source.ScalarAsync<string>(sql, cancellationToken, actor, argument);
        return JsonSerializer.Deserialize<Page>(json, _json)!;
    }

    internal sealed record Page(ReadRow[] Items, int? Total, bool HasMore);

    internal sealed class ReadRow
    {
        public Guid Id { get; init; }
        public long Version { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? ModifiedAt { get; init; }
        public string Title { get; init; } = null!;
        public string Slug { get; init; } = null!;
        public string[] Tags { get; init; } = [];
        public string? Content { get; init; }
        public string? Excerpt { get; init; }
        public string LangCode { get; init; } = "";
        public ReadType PostType { get; init; } = null!;
        public ReadStatus? PostStatus { get; init; }
        public ReadAuthor User { get; init; } = null!;
        public CmsMetaJson.Value[] MetaValues { get; init; } = [];
        public PostCategorySummary[]? Categories { get; init; }
        public JsonElement TypeDefinition { get; init; }
        public ReadGridCell[]? GridColumns { get; init; }

        public PostSummary ToReadSummary()
            => this.ToSummary() with
            {
                GridCells = GridColumns?.Select(cell =>
                    new PostGridCell(cell.Field, cell.Values.Select(value => value.ToDetail(cell.Field)).ToArray(), cell.PostTitles))
                    .ToArray(),
            };
    }

    internal sealed record ReadGridCell(MetaFieldDto Field, CmsMetaJson.Value[] Values, string? PostTitles);
    internal sealed record ReadType(string TypeName, List<string> EnabledFeatures);
    internal sealed record ReadStatus(string Slug, string Title);
    internal sealed record ReadAuthor(Guid Id, string? UserName, string? FirstName, string? LastName);
}
