using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Contracts.Extensions;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Extensions;
using Mars.Data.Repositories.Helpers;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories;

internal class PostTypeRepository : IPostTypeRepository, IDisposable
{
    private readonly MarsDbContext _marsDbContext;
    private bool _disposed;

    private IQueryable<PostTypeEntity> CatalogTypes => _marsDbContext.Database.IsNpgsql()
        ? _marsDbContext.PostTypes.FromSqlRaw("SELECT * FROM cms.read_post_types()")
        : _marsDbContext.PostTypes;

    IQueryable<PostTypeEntity> _listAllQuery => CatalogTypes.OrderByDescending(s => s.CreatedAt);

    public PostTypeRepository(MarsDbContext marsDbContext)
    {
        _marsDbContext = marsDbContext;
    }

    public async Task<PostTypeSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await CatalogTypes.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToSummary();

    IQueryable<PostTypeEntity> InternalDetail => _marsDbContext.PostTypes.AsNoTracking()
                                                                        .Include(s => s.Statuses)
                                                                        .Include(s => s.MetaFields)
                                                                        .Include(s => s.Presentation);

    public async Task<PostTypeDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => _marsDbContext.Database.IsNpgsql()
            ? (await PostTypeDefinitions.ReadAsync(_marsDbContext, id, null, cancellationToken)).SingleOrDefault()
            : (await InternalDetail.AsSingleQuery().FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToDetail();

    public async Task<PostTypeSummary?> GetByName(string name, CancellationToken cancellationToken)
        => (await CatalogTypes.AsNoTracking().FirstOrDefaultAsync(s => s.TypeName == name, cancellationToken))?.ToSummary();

    public async Task<PostTypeDetail?> GetDetailByName(string name, CancellationToken cancellationToken)
        => _marsDbContext.Database.IsNpgsql()
            ? (await PostTypeDefinitions.ReadAsync(_marsDbContext, null, name, cancellationToken)).SingleOrDefault()
            : (await InternalDetail.FirstOrDefaultAsync(s => s.TypeName == name, cancellationToken))?.ToDetail();

    public Task<bool> TypeNameExist(string name, CancellationToken cancellationToken)
        => CatalogTypes.AsNoTracking().AnyAsync(s => s.TypeName == name, cancellationToken);

    public async Task<Guid> Create(CreatePostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return await PostTypeDefinitions.SaveAsync(_marsDbContext, query.ToEntity(), null,
            create: true, saveOptions: true, cancellationToken);
    }

    public async Task Update(UpdatePostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        await PostTypeDefinitions.SaveAsync(_marsDbContext, query.ToEntity(), query.ExpectedVersion,
            create: false, saveOptions: query.SystemFields is not null, cancellationToken);
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (await PostTypeDefinitions.DeleteAsync(_marsDbContext, [id], cancellationToken) == 0)
            throw new NotFoundException();
    }

    public async Task<int> DeleteMany(DeleteManyPostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return await PostTypeDefinitions.DeleteAsync(_marsDbContext, query.Ids.ToArray(), cancellationToken);
    }

    /// <summary>
    /// Throws if this class has been disposed.
    /// </summary>
    protected void ThrowIfDisposed()
    {
        ObjectDisposedThrowHelper.ThrowIf(_disposed, this);
    }

    /// <summary>
    /// Dispose the store
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
    }

    public async Task<IReadOnlyCollection<PostTypeSummary>> ListAll(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        return (await _listAllQuery.AsNoTracking().ToListAsync(cancellationToken)).ToSummaryList();
    }

    public async Task<IReadOnlyCollection<PostTypeSummary>> ListAllIds(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        return (await _listAllQuery.AsNoTracking()
                                    .Where(s => ids.Contains(s.Id))
                                    .ToListAsync(cancellationToken))
                                    .ToSummaryList();
    }

    public async Task<IReadOnlyCollection<PostTypeSummary>> ListAllActive(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        return (await _listAllQuery.AsNoTracking().Where(s => !s.Disabled).ToListAsync(cancellationToken)).ToSummaryList();
    }

    public async Task<IReadOnlyCollection<PostTypeDetail>> ListAllDetail(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        return _marsDbContext.Database.IsNpgsql()
            ? await PostTypeDefinitions.ReadAsync(_marsDbContext, null, null, cancellationToken)
            : (await InternalDetail.ToListAsync(cancellationToken)).ToDetailList();
    }

    IQueryable<PostTypeEntity> ListFilterQuery(ListPostTypeQuery query) => _listAllQuery
                                    .AsNoTracking()
                                    .Where(s => query.IncludeComponent || s.Visibility == EPostTypeVisibility.Public)
                                    .Where(s => query.Search == null
                                    || (EF.Functions.ILike(s.TypeName, $"%{query.Search}%")
                                        || EF.Functions.ILike(s.Title, $"%{query.Search}%")));

    public async Task<ListDataResult<PostTypeSummary>> List(ListPostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = ListFilterQuery(query);

        var list = await queryable.ToListDataResult(query, cancellationToken);

        return list.ToMap(PostTypeMapping.ToSummaryList);
    }

    public async Task<PagingResult<PostTypeSummary>> ListTable(ListPostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = ListFilterQuery(query);

        var list = await queryable.ToPagingResult(query, cancellationToken);

        return list.ToMap(PostTypeMapping.ToSummaryList);

    }

    public async Task UpdatePresentation(UpdatePostTypePresentationQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var entity = await _marsDbContext.PostTypes.Include(s => s.Presentation)
                                                    .FirstOrDefaultAsync(s => s.Id == query.Id, cancellationToken)
                                                    ?? throw new NotFoundException();

        if (entity.Presentation is null)
        {
            entity.Presentation = new()
            {
                ListViewTemplateSourceUri = query.ListViewTemplate.AsNullIfEmpty(),
                GridSettings = query.Grid.ToJsonNode(),
            };
        }
        else
        {
            entity.Presentation.ListViewTemplateSourceUri = query.ListViewTemplate.AsNullIfEmpty();
            entity.Presentation.GridSettings = query.Grid.ToJsonNode();
        }

        // раскладка формы живёт в общих опциях типа, а не в презентации
        entity.Options = entity.Options.WithFormLayout(query.Form);

        entity.ModifiedAt = DateTimeOffset.Now;

        await _marsDbContext.SaveChangesAsync(cancellationToken);
    }
}
