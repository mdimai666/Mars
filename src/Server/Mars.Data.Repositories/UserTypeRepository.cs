using Mars.Contracts.Common;
using Mars.Contracts.Extensions;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Extensions;
using Mars.Data.Repositories.Mappings;
using Mars.Identity.Abstractions.Dto.UserTypes;
using Mars.Identity.Abstractions.Repositories;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories;

internal class UserTypeRepository : IUserTypeRepository, IDisposable
{
    private readonly MarsDbContext _marsDbContext;
    private bool _disposed;

    IQueryable<UserTypeEntity> _listAllQuery => _marsDbContext.UserTypes.OrderByDescending(s => s.CreatedAt);

    public UserTypeRepository(MarsDbContext marsDbContext)
    {
        _marsDbContext = marsDbContext;
    }

    public async Task<UserTypeSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await _marsDbContext.UserTypes.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToSummary();

    IQueryable<UserTypeEntity> InternalDetail => _marsDbContext.UserTypes.AsNoTracking()
                                                        .Include(s => s.MetaFields);

    public async Task<UserTypeDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
                                        => (await InternalDetail
                                            .FirstOrDefaultAsync(s => s.Id == id, cancellationToken))
                                            ?.ToDetail();
    public async Task<UserTypeSummary?> GetByName(string name, CancellationToken cancellationToken)
                                        => (await InternalDetail
                                            .FirstOrDefaultAsync(s => s.TypeName == name, cancellationToken))
                                            ?.ToSummary();
    public async Task<UserTypeDetail?> GetDetailByName(string name, CancellationToken cancellationToken)
                                        => (await InternalDetail
                                            .FirstOrDefaultAsync(s => s.TypeName == name, cancellationToken))
                                            ?.ToDetail();

    public Task<bool> TypeNameExist(string name, CancellationToken cancellationToken)
        => _marsDbContext.UserTypes.AsNoTracking().AnyAsync(s => s.TypeName == name, cancellationToken);

    public async Task<Guid> Create(CreateUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var entity = query.ToEntity();

        await _marsDbContext.UserTypes.AddAsync(entity, cancellationToken);
        await SaveChanges(cancellationToken);

        return entity.Id;
    }

    public async Task Update(UpdateUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var isPostgreSql = _marsDbContext.Database.IsNpgsql();
        await using var transaction = isPostgreSql && _marsDbContext.Database.CurrentTransaction is null
            ? await _marsDbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        if (isPostgreSql)
            // Read the definitions after acquiring the lock so concurrent updates cannot apply a stale field diff.
            await _marsDbContext.Database.ExecuteSqlAsync(
                $"SELECT id FROM core.user_types WHERE id = {query.Id} FOR NO KEY UPDATE", cancellationToken);

        var entity = await _marsDbContext.UserTypes.Include(s => s.MetaFields!)
                                                        .ThenInclude(s => s.Variants)
                                                    .FirstOrDefaultAsync(s => s.Id == query.Id, cancellationToken)
                                                    ?? throw new NotFoundException();

        var modifiedAt = DateTimeOffset.Now;
        entity.Title = query.Title;
        entity.TypeName = query.TypeName;
        entity.Tags = query.Tags.ToList();
        MetaFieldsTools.ModifyMetaFields(_marsDbContext, entity.MetaFields!, query.MetaFields, modifiedAt);

        entity.ModifiedAt = modifiedAt;

        await SaveChanges(cancellationToken);
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
    }

    private async Task SaveChanges(CancellationToken cancellationToken)
    {
        try
        {
            await _marsDbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { ConstraintName: "user_field_storage" } storage)
        {
            throw MarsValidationException.FromSingleError(storage.ColumnName ?? "MetaFields", storage.MessageText);
        }
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var entity = await _marsDbContext.UserTypes.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        _marsDbContext.Remove(entity);
        await _marsDbContext.SaveChangesAsync(cancellationToken);
    }

    public Task<int> DeleteMany(DeleteManyUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return _marsDbContext.UserTypes.Where(s => query.Ids.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken);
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

    private IQueryable<UserTypeEntity> ListAllInternal(ListAllUserTypeQuery query)
    {
        var list = _listAllQuery.AsNoTracking();

        if (query.Ids is { Count: > 0 })
        {
            list = list.Where(u => query.Ids.Contains(u.Id));
        }

        return list;
    }

    public async Task<IReadOnlyCollection<UserTypeSummary>> ListAll(ListAllUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return (await ListAllInternal(query).ToListAsync(cancellationToken)).ToSummaryList();
    }

    public async Task<IReadOnlyCollection<UserTypeDetail>> ListAllDetail(ListAllUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return (await ListAllInternal(query).Include(s => s.MetaFields).ToListAsync(cancellationToken)).ToDetailList();
    }

    IQueryable<UserTypeEntity> ListFilterQuery(ListUserTypeQuery query) => _listAllQuery
                                    .AsNoTracking().Where(s => query.Search == null
                                    || (EF.Functions.ILike(s.TypeName, $"%{query.Search}%")
                                        || EF.Functions.ILike(s.Title, $"%{query.Search}%")));

    public async Task<ListDataResult<UserTypeSummary>> List(ListUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = ListFilterQuery(query);

        var list = await queryable.ToListDataResult(query, cancellationToken);

        return list.ToMap(UserTypeMapping.ToSummaryList);
    }

    public async Task<PagingResult<UserTypeSummary>> ListTable(ListUserTypeQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = ListFilterQuery(query);

        var list = await queryable.ToPagingResult(query, cancellationToken);

        return list.ToMap(UserTypeMapping.ToSummaryList);

    }
}
