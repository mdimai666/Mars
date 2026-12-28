using System.Text.Json;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostCategoryTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class PostCategoryTypeRepository(NpgsqlDataSource source, CmsUserContext context) : IPostCategoryTypeRepository
{
    private bool _disposed;

    public async Task<PostCategoryTypeSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], null, false, MapSummary, cancellationToken)).SingleOrDefault();

    public async Task<PostCategoryTypeSummary?> GetByName(string name, CancellationToken cancellationToken)
        => (await ReadAsync(null, name, false, MapSummary, cancellationToken)).FirstOrDefault();

    public async Task<PostCategoryTypeDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], null, true, MapDetail, cancellationToken)).SingleOrDefault();

    public async Task<PostCategoryTypeDetail?> GetDetailByName(string name, CancellationToken cancellationToken)
        => (await ReadAsync(null, name, true, MapDetail, cancellationToken)).FirstOrDefault();

    public Task<bool> TypeNameExist(string name, CancellationToken cancellationToken)
        => source.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM cms.read_post_category_types($1::jsonb, NULL, $2, NULL))",
            cancellationToken, context.Serialize(), name);

    public Task<Guid> Create(CreatePostCategoryTypeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var id = query.Id.GetValueOrDefault();
        return SaveAsync(id == Guid.Empty ? Guid.CreateVersion7() : id, true, query.Title, query.TypeName, query.Tags,
            query.MetaFields, cancellationToken);
    }

    public async Task Update(UpdatePostCategoryTypeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await SaveAsync(query.Id, false, query.Title, query.TypeName, query.Tags, query.MetaFields, cancellationToken);
    }

    private async Task<Guid> SaveAsync(Guid id, bool creating, string title, string typeName,
        IReadOnlyCollection<string> tags, IReadOnlyCollection<MetaFieldDto> fields, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            return await source.ScalarAsync<Guid?>("SELECT cms.save_post_category_type($1::jsonb, $2, $3, $4, $5, $6, $7::jsonb)",
                cancellationToken, context.Serialize(), id, creating, title, typeName, tags.ToArray(), PostTypeDefinitions.WriteFields(fields).ToJsonString())
                ?? throw new NotFoundException();
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_category_type_field_owner")
        {
            throw MarsValidationException.FromSingleError("MetaFields", error.MessageText);
        }
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await DeleteAsync([id], cancellationToken) == 0) throw new NotFoundException();
    }

    public Task<int> DeleteMany(DeleteManyPostCategoryTypeQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return DeleteAsync(query.Ids.ToArray(), cancellationToken);
    }

    private Task<int> DeleteAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<int>("SELECT cms.delete_post_category_types($1::jsonb, $2)", cancellationToken, context.Serialize(), ids);
    }

    public void Dispose() => _disposed = true;

    public async Task<IReadOnlyCollection<PostCategoryTypeSummary>> ListAll(ListAllPostCategoryTypeQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids is { Count: > 0 } ? query.Ids.ToArray() : null, null, false, MapSummary, cancellationToken);

    public async Task<IReadOnlyCollection<PostCategoryTypeDetail>> ListAllDetail(ListAllPostCategoryTypeQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids is { Count: > 0 } ? query.Ids.ToArray() : null, null, true, MapDetail, cancellationToken);

    private async Task<T[]> ReadAsync<T>(Guid[]? ids, string? name, bool detail, Func<NpgsqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var projection = detail ? ", cms.read_post_category_type_fields($1::jsonb, t.id)::text" : "";
        await using var command = source.CreateCommand($"""
            SELECT to_jsonb(t)::text{projection} FROM cms.read_post_category_types($1::jsonb, $2::uuid[], $3::text, NULL) AS t
            ORDER BY created_at DESC, id
            """, context.Serialize(), ids, name);
        return await CmsSql.ReadAsync(command, map, cancellationToken);
    }

    public async Task<ListDataResult<PostCategoryTypeSummary>> List(ListPostCategoryTypeQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        var order = CmsSql.Sort(query.Sort, key => key switch
        {
            "CreatedAt" => "created_at",
            "ModifiedAt" => "modified_at",
            "Title" => "title",
            "TypeName" => "type_name",
            "Tags" => "tags",
            _ => "id",
        });
        var total = query.IncludeTotalCount ? ", count(*) OVER ()::integer" : "";
        await using var command = source.CreateCommand($"""
            SELECT to_jsonb(t)::text{total} FROM cms.read_post_category_types($1::jsonb, NULL, NULL, $2::text) AS t
            ORDER BY {order} OFFSET $3 LIMIT $4
            """, context.Serialize(), CmsSql.SearchPattern(query.Search), Math.Max(0, query.Skip), Math.Max(0L, (long)query.Take + 1));
        return await CmsSql.ReadPageAsync(command, query, MapSummary, cancellationToken);
    }

    public async Task<PagingResult<PostCategoryTypeSummary>> ListTable(ListPostCategoryTypeQuery query, CancellationToken cancellationToken)
    {
        var list = await List(query, cancellationToken);
        return list.Items.Count == 0 && !list.HasMoreData
            ? PagingResult<PostCategoryTypeSummary>.Empty()
            : new(list.Items, query, list.HasMoreData, list.TotalCount);
    }

    private static PostCategoryTypeSummary MapSummary(NpgsqlDataReader row)
        => JsonSerializer.Deserialize<PostCategoryTypeSummary>(row.GetString(0), CmsMetaJson.Options)!;

    private static PostCategoryTypeDetail MapDetail(NpgsqlDataReader row)
    {
        using var json = JsonDocument.Parse(row.GetString(0));
        var summary = json.RootElement.Deserialize<PostCategoryTypeSummary>(CmsMetaJson.Options)!;
        var modified = json.RootElement.GetProperty("modified_at");
        return new()
        {
            Id = summary.Id, CreatedAt = summary.CreatedAt, TypeName = summary.TypeName, Title = summary.Title,
            Tags = summary.Tags, ModifiedAt = modified.ValueKind == JsonValueKind.Null ? null : modified.GetDateTimeOffset(),
            MetaFields = JsonSerializer.Deserialize<MetaFieldDto[]>(row.GetString(1), CmsMetaJson.Options)!,
        };
    }
}
