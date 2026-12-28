using System.Globalization;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Contracts.Extensions;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Core.Utils;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Extensions;
using Mars.Data.Repositories.Helpers;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories;

internal class PostTypeRepository : IPostTypeRepository, IDisposable
{
    private readonly MarsDbContext _marsDbContext;
    private bool _disposed;

    IQueryable<PostTypeEntity> _listAllQuery => _marsDbContext.PostTypes.OrderByDescending(s => s.CreatedAt);

    public PostTypeRepository(MarsDbContext marsDbContext)
    {
        _marsDbContext = marsDbContext;
    }

    public async Task<PostTypeSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await _marsDbContext.PostTypes.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToSummary();

    IQueryable<PostTypeEntity> InternalDetail => _marsDbContext.PostTypes.AsNoTracking()
                                                                        .Include(s => s.Statuses)
                                                                        .Include(s => s.MetaFields)
                                                                        .Include(s => s.Presentation);

    public async Task<PostTypeDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await InternalDetail.AsSingleQuery().FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToDetail();

    public async Task<PostTypeSummary?> GetByName(string name, CancellationToken cancellationToken)
        => (await _marsDbContext.PostTypes.AsNoTracking().FirstOrDefaultAsync(s => s.TypeName == name, cancellationToken))?.ToSummary();

    public async Task<PostTypeDetail?> GetDetailByName(string name, CancellationToken cancellationToken)
        => (await InternalDetail.FirstOrDefaultAsync(s => s.TypeName == name, cancellationToken))?.ToDetail();

    public Task<bool> TypeNameExist(string name, CancellationToken cancellationToken)
        => _marsDbContext.PostTypes.AsNoTracking().AnyAsync(s => s.TypeName == name, cancellationToken);

    public async Task<Guid> Create(CreatePostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var entity = query.ToEntity();

        await _marsDbContext.PostTypes.AddAsync(entity, cancellationToken);
        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);

        return entity.Id;
    }

    public async Task Update(UpdatePostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var isPostgreSql = _marsDbContext.Database.IsNpgsql();
        await using var transaction = isPostgreSql && _marsDbContext.Database.CurrentTransaction is null
            ? await _marsDbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (isPostgreSql)
        {
            try
            {
                var versionParameter = query.ExpectedVersion?.ToString(CultureInfo.InvariantCulture);
                var locked = await _marsDbContext.Database.SqlQuery<bool>($"""
                    SELECT cms.lock_post_type_edit({query.Id}, {versionParameter}::xid) AS "Value"
                    """).SingleAsync(cancellationToken);
                if (!locked) throw new NotFoundException();
            }
            catch (PostgresException error) when (error.ConstraintName == "cms_post_type_edit_version")
            {
                throw new ExpiredVersionTokenException("VersionToken Expired", error);
            }
        }

        var entity = await _marsDbContext.PostTypes.Include(s => s.MetaFields!)
                                                        .ThenInclude(s => s.Variants)
                                                    .Include(s => s.Statuses)
                                                    .FirstOrDefaultAsync(s => s.Id == query.Id, cancellationToken)
                                                    ?? throw new NotFoundException();
        if (!isPostgreSql && query.ExpectedVersion is uint expectedVersion && entity.Version != expectedVersion)
            throw new ExpiredVersionTokenException("VersionToken Expired");

        var oldTypeName = entity.TypeName;
        entity.UpdateEntity(query);
        var modifiedAt = entity.ModifiedAt!.Value;

        ModifyStatusList(entity, query, modifiedAt);
        MetaFieldsTools.ModifyMetaFields(_marsDbContext, entity.MetaFields!, query.MetaFields, modifiedAt);

        if (oldTypeName != entity.TypeName)
            await PropagateTypeNameInRelationTargetsAsync(oldTypeName, entity.TypeName, cancellationToken);

        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);
        if (transaction is not null)
        {
            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            catch (Exception error) when (PostScalarStorage.ValidationError(error) is { } validation)
            {
                throw validation;
            }
        }
    }

    /// <summary>
    /// При переименовании типа обновляет цели связей "Post.&lt;староеИмя&gt;" у всех мета-полей
    /// </summary>
    async Task PropagateTypeNameInRelationTargetsAsync(string oldTypeName, string newTypeName, CancellationToken cancellationToken)
    {
        var oldModel = $"Post.{oldTypeName}";
        var newModel = $"Post.{newTypeName}";

        // уже отслеживаемые поля (например, поля самого переименованного типа) правим в памяти,
        // чтобы SaveChanges не перезаписал ExecuteUpdate
        var tracked = _marsDbContext.ChangeTracker.Entries<MetaFieldEntity>()
                                    .Where(e => e.Entity.ModelName == oldModel)
                                    .Select(e => e.Entity)
                                    .ToList();
        foreach (var field in tracked)
        {
            field.ModelName = newModel;
        }
        var trackedIds = tracked.Select(f => f.Id).ToList();

        await _marsDbContext.MetaFields
            .Where(f => f.ModelName == oldModel && !trackedIds.Contains(f.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.ModelName, newModel), cancellationToken);
    }

    void ModifyStatusList(PostTypeEntity entity, UpdatePostTypeQuery query, DateTimeOffset modifiedAt)
    {
        var existStatuses = entity.Statuses ??= [];
        var newStatuses = query.PostStatusList.Select(s => s.ToEntity(modifiedAt)).ToList();

        var statusDiff = DiffList.FindDifferencesBy(existStatuses.ToList(), newStatuses, s => s.Id);
        if (statusDiff.HasChanges)
        {
            foreach (var item in statusDiff.ToRemove)
            {
                existStatuses.Remove(item);
                _marsDbContext.Remove(item);
            }
            foreach (var item in statusDiff.ToAdd)
            {
                item.CreatedAt = modifiedAt;
                item.ModifiedAt = null;
                item.PostTypeId = entity.Id;
                // Add в контекст обязателен: через навигацию сущность с заполненным
                // первичным ключом прикрепилась бы как Modified (UPDATE вместо INSERT)
                _marsDbContext.Add(item);
                existStatuses.Add(item);
            }
        }
        foreach (var item in existStatuses.Except(statusDiff.ToRemove).Except(statusDiff.ToAdd))
        {
            var q = newStatuses.First(s => s.Id == item.Id);
            item.Slug = q.Slug;
            item.Title = q.Title;
            item.Color = q.Color;
            item.Order = q.Order;
            item.ModifiedAt = modifiedAt;
        }
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var entity = await _marsDbContext.PostTypes.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        _marsDbContext.Remove(entity);
        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);
    }

    public async Task<int> DeleteMany(DeleteManyPostTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        try
        {
            return await _marsDbContext.PostTypes.Where(s => query.Ids.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken);
        }
            catch (Exception error) when (PostScalarStorage.ValidationError(error) is { } validation)
        {
            throw validation;
        }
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

        return (await InternalDetail.ToListAsync(cancellationToken)).ToDetailList();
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
