using System.Text.Json;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class PostCategoryRepository(NpgsqlDataSource source, CmsUserContext context) : IPostCategoryRepository
{
    private const string ReadFunction = "cms.read_post_categories($1::jsonb, $2::uuid[], $3::text, $4::text, $5::text, $6::text)";
    private bool _disposed;

    public async Task<PostCategorySummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], null, null, null, false, MapSummary, cancellationToken)).SingleOrDefault();

    public async Task<PostCategoryDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], null, null, null, true, MapDetail, cancellationToken)).SingleOrDefault();

    public async Task<PostCategoryDetail?> GetDetailBySlug(string slug, string type, CancellationToken cancellationToken)
        => (await ReadAsync(null, type, null, slug, true, MapDetail, cancellationToken)).FirstOrDefault();

    public async Task<PostCategoryEditDetail?> GetPostCategoryEditDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], null, null, null, true, MapEditDetail, cancellationToken)).SingleOrDefault();

    public Task<Guid> Create(CreatePostCategoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var id = query.Id.GetValueOrDefault();
        return SaveAsync(id == Guid.Empty ? Guid.CreateVersion7() : id, true, query.Title, query.Slug, query.Tags,
            query.PostCategoryTypeId, query.PostTypeId, query.ParentId, query.Disabled, query.MetaValues, cancellationToken);
    }

    public async Task Update(UpdatePostCategoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Id == query.ParentId) throw new ArgumentException();
        await SaveAsync(query.Id, false, query.Title, query.Slug, query.Tags, query.PostCategoryTypeId,
            query.PostTypeId, query.ParentId, query.Disabled, query.MetaValues, cancellationToken);
    }

    private async Task<Guid> SaveAsync(Guid id, bool creating, string title, string slug, IReadOnlyCollection<string> tags,
        Guid categoryTypeId, Guid postTypeId, Guid? parentId, bool disabled, IReadOnlyCollection<ModifyMetaValueDetailQuery>? values,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var meta = values is null ? null : CmsMetaJson.WriteValues(values.Select(CmsMetaJson.WriteValue.FromQuery));
        try
        {
            return await source.ScalarAsync<Guid?>(
                "SELECT cms.save_post_category($1::jsonb, $2, $3, $4, $5, $6, $7, $8, $9::uuid, $10, $11::jsonb)",
                cancellationToken, context.Serialize(), id, creating, title, slug, tags.ToArray(), categoryTypeId, postTypeId, parentId, disabled, meta)
                ?? throw new NotFoundException();
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_post_category_parent")
        {
            throw MarsValidationException.FromSingleError("ParentId", error.MessageText);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_category_meta_owner")
        {
            throw MarsValidationException.FromSingleError("MetaValues", error.MessageText);
        }
    }

    public Task RecalculateAllCategoryPathsHierarchy(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.rebuild_post_category_paths($1::jsonb, NULL, NULL)", cancellationToken, context.Serialize());

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await DeleteAsync([id], cancellationToken) == 0) throw new NotFoundException();
    }

    public Task<int> DeleteMany(DeleteManyPostCategoryQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return DeleteAsync(query.Ids.ToArray(), cancellationToken);
    }

    private Task<int> DeleteAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<int>("SELECT cms.delete_post_categories($1::jsonb, $2)", cancellationToken, context.Serialize(), ids);
    }

    public void Dispose() => _disposed = true;

    public async Task<IReadOnlyCollection<PostCategorySummary>> ListAll(ListAllPostCategoryQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), query.Type, query.PostTypeName, null, false, MapSummary, cancellationToken);

    public async Task<IReadOnlyCollection<PostCategoryDetail>> ListAllDetail(ListAllPostCategoryQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), query.Type, query.PostTypeName, null, true, MapDetail, cancellationToken);

    private async Task<T[]> ReadAsync<T>(Guid[]? ids, string? type, string? postType, string? slug, bool detail,
        Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var projection = detail ? ", cms.read_post_category_detail($1::jsonb, c.id)::text" : "";
        await using var command = source.CreateCommand($"""
            SELECT to_jsonb(c)::text{projection} FROM {ReadFunction} AS c ORDER BY c.slug_path, c.id
            """, context.Serialize(), ids, type, postType, slug, null);
        return await CmsSql.ReadAsync(command, map, cancellationToken);
    }

    public Task<ListDataResult<PostCategorySummary>> List(ListPostCategoryQuery query, CancellationToken cancellationToken)
        => ReadPageAsync(query, false, MapSummary, cancellationToken);

    public Task<ListDataResult<PostCategoryDetail>> ListDetail(ListPostCategoryQuery query, CancellationToken cancellationToken)
        => ReadPageAsync(query, true, MapDetail, cancellationToken);

    public async Task<PagingResult<PostCategorySummary>> ListTable(ListPostCategoryQuery query, CancellationToken cancellationToken)
        => Table(await List(query, cancellationToken), query);

    public async Task<PagingResult<PostCategoryDetail>> ListTableDetail(ListPostCategoryQuery query, CancellationToken cancellationToken)
        => Table(await ListDetail(query, cancellationToken), query);

    private static PagingResult<T> Table<T>(ListDataResult<T> list, ListPostCategoryQuery query)
        => list.Items.Count == 0 && !list.HasMoreData ? PagingResult<T>.Empty() : new(list.Items, query, list.HasMoreData, list.TotalCount);

    private async Task<ListDataResult<T>> ReadPageAsync<T>(ListPostCategoryQuery query, bool detail,
        Func<NpgsqlDataReader, T> map, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);

        var order = string.IsNullOrEmpty(query.Sort) ? "slug_path, id" : CmsSql.Sort(query.Sort, key => key switch
        {
            "CreatedAt" => "created_at",
            "ModifiedAt" => "modified_at",
            "Title" => "title",
            "Slug" => "slug",
            "Tags" => "tags",
            "Disabled" => "disabled",
            "PostTypeId" => "post_type_id",
            "PostCategoryTypeId" => "post_category_type_id",
            "ParentId" => "parent_id",
            "RootId" => "root_id",
            "Path" => "path",
            "SlugPath" => "slug_path",
            "PathIds" => "path_ids",
            "LevelsCount" => "levels_count",
            _ => "id",
        });
        var projection = detail ? ", cms.read_post_category_detail($1::jsonb, c.id)::text" : "";
        var total = query.IncludeTotalCount ? ", count(*) OVER ()::integer" : "";
        await using var command = source.CreateCommand($"""
            SELECT to_jsonb(c)::text{projection}{total} FROM {ReadFunction} AS c
            ORDER BY {order} OFFSET $7 LIMIT $8
            """, context.Serialize(), null, query.Type, query.PostTypeName, null, query.Search, Math.Max(0, query.Skip), Math.Max(0L, (long)query.Take + 1));
        return await CmsSql.ReadPageAsync(command, query, map, cancellationToken);
    }

    public async Task<bool> ExistAsync(Guid id, CancellationToken cancellationToken)
        => await ExistAllAsync([id], cancellationToken);

    public async Task<bool> ExistAllAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
        => ids.Count == 0 || ids.Count == await source.ScalarAsync<int>(
            "SELECT count(*)::integer FROM cms.read_post_categories($1::jsonb, $2, NULL, NULL, NULL, NULL)", cancellationToken, context.Serialize(), ids.ToArray());

    private static PostCategorySummary MapSummary(NpgsqlDataReader row)
        => JsonSerializer.Deserialize<PostCategorySummary>(row.GetString(0), CmsMetaJson.Options)!;

    private static PostCategoryDetail MapDetail(NpgsqlDataReader row)
    {
        var category = MapSummary(row);
        var payload = JsonSerializer.Deserialize<Details>(row.GetString(1), CmsMetaJson.Options)!;
        using var baseRow = JsonDocument.Parse(row.GetString(0));
        return new()
        {
            Id = category.Id, CreatedAt = category.CreatedAt, ModifiedAt = category.ModifiedAt, Title = category.Title,
            Slug = category.Slug, Tags = category.Tags, Path = category.Path, SlugPath = category.SlugPath,
            PathIds = category.PathIds, LevelsCount = category.LevelsCount, Type = payload.Type, PostType = payload.PostType,
            Disabled = baseRow.RootElement.GetProperty("disabled").GetBoolean(),
            MetaValues = CmsMetaJson.ToDictionary(payload.MetaValues, preserveVariantOrder: false),
        };
    }

    private static PostCategoryEditDetail MapEditDetail(NpgsqlDataReader row)
    {
        var category = MapSummary(row);
        var payload = JsonSerializer.Deserialize<Details>(row.GetString(1), CmsMetaJson.Options)!;
        using var baseRow = JsonDocument.Parse(row.GetString(0));
        var parent = baseRow.RootElement.GetProperty("parent_id");
        return new()
        {
            Id = category.Id, CreatedAt = category.CreatedAt, ModifiedAt = category.ModifiedAt, Title = category.Title,
            Slug = category.Slug, Tags = category.Tags, PathIds = category.PathIds, Type = payload.Type, PostType = payload.PostType,
            ParentId = parent.ValueKind == JsonValueKind.Null ? null : parent.GetGuid(),
            Disabled = baseRow.RootElement.GetProperty("disabled").GetBoolean(),
            MetaValues = payload.MetaValues.Select(value => value.ToDetail()).ToArray(),
        };
    }

    private sealed record Details(string Type, string PostType, CmsMetaJson.Value[] MetaValues);
}
