using System.Text.Json;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Data.Repositories.Helpers;
using Mars.Forms.Contracts;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class PostTypeRepository(NpgsqlDataSource source, CmsUserContext context) : IPostTypeRepository
{
    private const string Summary = "(to_jsonb(t) - 'xmin' || jsonb_build_object('version', t.xmin::text::bigint))::text";
    private const string Filter = """
        ($2 OR t.visibility = 0) AND ($3::text IS NULL OR t.type_name ILIKE $3 OR t.title ILIKE $3)
        """;
    private bool _disposed;

    public async Task<PostTypeSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await ReadSummariesAsync([id], null, false, cancellationToken)).SingleOrDefault();

    public async Task<PostTypeSummary?> GetByName(string name, CancellationToken cancellationToken)
        => (await ReadSummariesAsync(null, name, false, cancellationToken)).SingleOrDefault();

    public async Task<PostTypeDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await PostTypeDefinitions.ReadAsync(source, context.Serialize(), id, null, cancellationToken)).SingleOrDefault();

    public async Task<PostTypeDetail?> GetDetailByName(string name, CancellationToken cancellationToken)
        => (await PostTypeDefinitions.ReadAsync(source, context.Serialize(), null, name, cancellationToken)).SingleOrDefault();

    public Task<bool> TypeNameExist(string name, CancellationToken cancellationToken)
        => source.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM cms.read_post_types($1::jsonb) WHERE type_name = $2)",
            cancellationToken, context.Serialize(), name);

    public Task<Guid> Create(CreatePostTypeQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        var id = query.Id.GetValueOrDefault();
        return PostTypeDefinitions.SaveAsync(source, context.Serialize(), id == Guid.Empty ? Guid.CreateVersion7() : id, query.TypeName,
            query.Title, query.Tags, query.EnabledFeatures, query.Disabled, query.Visibility, query.ImageFieldKey,
            query.MetaFields, query.PostStatusList, query.SystemFields, null, true, cancellationToken);
    }

    public async Task Update(UpdatePostTypeQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        await PostTypeDefinitions.SaveAsync(source, context.Serialize(), query.Id, query.TypeName, query.Title, query.Tags,
            query.EnabledFeatures, query.Disabled, query.Visibility, query.ImageFieldKey, query.MetaFields,
            query.PostStatusList, query.SystemFields, query.ExpectedVersion, false, cancellationToken);
    }

    public Task<int> DeleteMany(IReadOnlyDictionary<Guid, uint> versions, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(versions);
        return PostTypeDefinitions.DeleteAsync(source, context.Serialize(), versions, cancellationToken);
    }

    public void Dispose() => _disposed = true;

    public async Task<IReadOnlyCollection<PostTypeSummary>> ListAll(CancellationToken cancellationToken)
        => await ReadSummariesAsync(null, null, false, cancellationToken);

    public async Task<IReadOnlyCollection<PostTypeSummary>> ListAllIds(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
        => await ReadSummariesAsync(ids.ToArray(), null, false, cancellationToken);

    public async Task<IReadOnlyCollection<PostTypeSummary>> ListAllActive(CancellationToken cancellationToken)
        => await ReadSummariesAsync(null, null, true, cancellationToken);

    public Task<IReadOnlyCollection<PostTypeDetail>> ListAllDetail(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PostTypeDefinitions.ReadAsync(source, context.Serialize(), null, null, cancellationToken);
    }

    public Task<IReadOnlyCollection<PostTypeDetail>> ListPublicDetail(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return PostTypeDefinitions.ReadAsync(source, "null", null, null, cancellationToken);
    }

    private async Task<PostTypeSummary[]> ReadSummariesAsync(Guid[]? ids, string? name, bool active, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var command = source.CreateCommand($"""
            SELECT {Summary}
            FROM cms.read_post_types($1::jsonb) AS t
            WHERE ($2::uuid[] IS NULL OR t.id = ANY($2)) AND ($3::text IS NULL OR t.type_name = $3)
              AND (NOT $4 OR NOT t.disabled)
            ORDER BY t.created_at DESC, t.id
            """, context.Serialize(), ids, name, active);
        return await CmsSql.ReadAsync(command, ReadSummary, cancellationToken);
    }

    public async Task<ListDataResult<PostTypeSummary>> List(ListPostTypeQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        var order = CmsSql.Sort(query.Sort, key => key switch
        {
            "CreatedAt" => "created_at",
            "ModifiedAt" => "modified_at",
            "Title" => "title",
            "TypeName" => "type_name",
            "Disabled" => "disabled",
            "Visibility" => "visibility",
            "ImageFieldKey" => "image_field_key",
            "Tags" => "tags",
            "EnabledFeatures" => "enabled_features",
            "Version" => "(xmin::text::bigint)",
            _ => "id",
        });
        var total = query.IncludeTotalCount ? ", count(*) OVER ()::integer" : "";
        await using var command = source.CreateCommand($"""
            SELECT {Summary}{total}
            FROM cms.read_post_types($1::jsonb) AS t
            WHERE {Filter}
            ORDER BY {order}
            OFFSET $4 LIMIT $5
            """, context.Serialize(), query.IncludeComponent, CmsSql.SearchPattern(query.Search), Math.Max(0, query.Skip), (long)query.Take + 1);
        return await CmsSql.ReadPageAsync(command, query, ReadSummary, cancellationToken);
    }

    public async Task<PagingResult<PostTypeSummary>> ListTable(ListPostTypeQuery query, CancellationToken cancellationToken)
    {
        var list = await List(query, cancellationToken);
        return list.Items.Count == 0 && !list.HasMoreData
            ? PagingResult<PostTypeSummary>.Empty()
            : new(list.Items, query, list.HasMoreData, list.TotalCount);
    }

    public async Task UpdatePresentation(UpdatePostTypePresentationQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        var saved = await source.ScalarAsync<bool>(
            "SELECT cms.update_post_type_presentation($1::jsonb, $2, $3::text, $4::jsonb, $5::jsonb)",
            cancellationToken, context.Serialize(), query.Id, query.ListViewTemplate.AsNullIfEmpty(), query.Grid.ToJsonNode()?.ToJsonString(),
            query.Form.ToJsonNode()?.ToJsonString());
        if (!saved)
            throw new NotFoundException();
    }

    private static PostTypeSummary ReadSummary(NpgsqlDataReader row)
        => JsonSerializer.Deserialize<PostTypeSummary>(row.GetString(0), CmsMetaJson.Options)!;
}
