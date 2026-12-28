using System.Text.Json;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class NavMenuRepository(NpgsqlDataSource source, CmsUserContext context) : INavMenuRepository
{
    private const string SummaryColumns = "id, created_at, title, slug, disabled, tags";
    private const string DetailColumns = SummaryColumns + ", modified_at, menu_items, class, style, roles, roles_inverse";
    private bool _disposed;

    public async Task<NavMenuSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], false, MapSummary, cancellationToken)).SingleOrDefault();

    public async Task<NavMenuDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], false, MapDetail, cancellationToken, detail: true)).SingleOrDefault();

    public async Task<Guid> Create(CreateNavMenuQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var id = query.Id.GetValueOrDefault();
        return await SaveAsync(id == Guid.Empty ? Guid.CreateVersion7() : id, true, query.Title, query.Slug,
            query.Disabled, query.Tags, query.MenuItems, query.Class, query.Style, query.Roles, query.RolesInverse, cancellationToken);
    }

    public async Task Update(UpdateNavMenuQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await SaveAsync(query.Id, false, query.Title, query.Slug, query.Disabled, query.Tags, query.MenuItems,
            query.Class, query.Style, query.Roles, query.RolesInverse, cancellationToken);
    }

    private async Task<Guid> SaveAsync(Guid id, bool creating, string title, string slug, bool disabled,
        IReadOnlyCollection<string> tags, IReadOnlyCollection<NavMenuItemDto> menuItems, string cssClass, string style,
        IReadOnlyCollection<string> roles, bool rolesInverse, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var items = JsonSerializer.Serialize(menuItems.Select(item => new
        {
            item.Id, item.ParentId, item.Title, item.Url, item.Icon, item.Roles, item.RolesInverse,
            item.Class, item.Style, item.OpenInNewTab, item.Disabled, item.IsHeader, item.IsDivider,
        }));
        return await source.ScalarAsync<Guid?>("""
            SELECT cms.save_nav_menu($1::jsonb, $2, $3, $4, $5, $6, $7, $8::jsonb, $9, $10, $11, $12)
            """, cancellationToken, context.Serialize(), id, creating, title, slug, disabled, tags.ToArray(), items, cssClass, style,
            roles.ToArray(), rolesInverse) ?? throw new NotFoundException();
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await DeleteMenusAsync([id], cancellationToken) == 0)
            throw new NotFoundException();
    }

    public Task<int> DeleteMany(DeleteManyNavMenuQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return DeleteMenusAsync(query.Ids.ToArray(), cancellationToken);
    }

    private Task<int> DeleteMenusAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<int>("SELECT cms.delete_nav_menus($1::jsonb, $2)", cancellationToken, context.Serialize(), ids);
    }

    public void Dispose() => _disposed = true;

    public async Task<IReadOnlyCollection<NavMenuSummary>> ListAll(ListAllNavMenuQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), false, MapSummary, cancellationToken);

    public async Task<IReadOnlyCollection<NavMenuDetail>> ListAllDetail(ListAllNavMenuQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), false, MapDetail, cancellationToken, detail: true);

    public async Task<IReadOnlyCollection<NavMenuDetail>> ListAllActiveDetail(ListAllNavMenuQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), true, MapDetail, cancellationToken, detail: true);

    private async Task<T[]> ReadAsync<T>(Guid[]? ids, bool active, Func<NpgsqlDataReader, T> map,
        CancellationToken cancellationToken, bool detail = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var columns = detail ? DetailColumns : SummaryColumns;
        var operation = active ? "cms.read_active_nav_menus($1::jsonb, $2::uuid[])" : "cms.read_nav_menus($1::jsonb, $2::uuid[], NULL)";
        await using var command = source.CreateCommand($"SELECT {columns} FROM {operation} ORDER BY created_at DESC, id", context.Serialize(), ids);
        return await CmsSql.ReadAsync(command, map, cancellationToken);
    }

    public async Task<ListDataResult<NavMenuSummary>> List(ListNavMenuQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);

        var order = CmsSql.Sort(query.Sort, key => key switch
        {
            "CreatedAt" => "created_at",
            "ModifiedAt" => "modified_at",
            "Title" => "title",
            "Slug" => "slug",
            "Disabled" => "disabled",
            "Tags" => "tags",
            "MenuItems" => "menu_items",
            "Class" => "class",
            "Style" => "style",
            "Roles" => "roles",
            "RolesInverse" => "roles_inverse",
            _ => "id",
        });
        var total = query.IncludeTotalCount ? ", count(*) OVER ()::integer" : "";
        await using var command = source.CreateCommand($"""
            SELECT {SummaryColumns}{total}
            FROM cms.read_nav_menus($1::jsonb, NULL, $2::text)
            ORDER BY {order}
            OFFSET $3 LIMIT $4
            """, context.Serialize(), CmsSql.SearchPattern(query.Search), Math.Max(0, query.Skip), Math.Max(0L, (long)query.Take + 1));
        return await CmsSql.ReadPageAsync(command, query, MapSummary, cancellationToken);
    }

    public async Task<PagingResult<NavMenuSummary>> ListTable(ListNavMenuQuery query, CancellationToken cancellationToken)
    {
        var result = await List(query, cancellationToken);
        return result.Items.Count == 0 && !result.HasMoreData
            ? PagingResult<NavMenuSummary>.Empty()
            : new(result.Items, query, result.HasMoreData, result.TotalCount);
    }

    private static NavMenuSummary MapSummary(NpgsqlDataReader row) => new()
    {
        Id = row.GetGuid(0),
        CreatedAt = row.GetFieldValue<DateTimeOffset>(1),
        Title = row.GetString(2),
        Slug = row.GetString(3),
        Disabled = row.GetBoolean(4),
        Tags = row.GetFieldValue<string[]>(5),
    };

    private static NavMenuDetail MapDetail(NpgsqlDataReader row) => new()
    {
        Id = row.GetGuid(0),
        CreatedAt = row.GetFieldValue<DateTimeOffset>(1),
        Title = row.GetString(2),
        Slug = row.GetString(3),
        Disabled = row.GetBoolean(4),
        Tags = row.GetFieldValue<string[]>(5),
        ModifiedAt = row.IsDBNull(6) ? null : row.GetFieldValue<DateTimeOffset>(6),
        MenuItems = row.IsDBNull(7) ? [] : JsonSerializer.Deserialize<NavMenuItemDto[]>(row.GetString(7))!,
        Class = row.GetString(8),
        Style = row.GetString(9),
        Roles = row.GetFieldValue<string[]>(10),
        RolesInverse = row.GetBoolean(11),
    };
}
