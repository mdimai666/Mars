using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Common;
using Mars.Contracts.Extensions;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Extensions;
using Mars.Data.OwnedTypes.Feedbacks;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories;

internal class FeedbackRepository : IFeedbackRepository, IDisposable
{
    private readonly MarsDbContext _marsDbContext;
    private bool _disposed;

    IQueryable<FeedbackEntity> _listAllQuery => _marsDbContext.Feedbacks.OrderByDescending(s => s.CreatedAt);

    public FeedbackRepository(MarsDbContext marsDbContext)
    {
        _marsDbContext = marsDbContext;
    }

    public async Task<FeedbackSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await _marsDbContext.Feedbacks.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToSummary();

    public async Task<FeedbackDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await _marsDbContext.Feedbacks.AsNoTracking().Include(s => s.AuthorizedUser).FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToDetail();

    public async Task<Guid> Create(CreateFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        if (_marsDbContext.Database.IsNpgsql())
        {
            var id = Guid.CreateVersion7();
            var kind = (int)TypeParse(query.Type);
            return await _marsDbContext.Database.SqlQuery<Guid>($"""
                SELECT cms.create_feedback({id}, {query.Title}, {kind}, {query.Content},
                    {query.Email}, {query.Phone}, {query.FilledUsername}, {query.AuthorizedUserId}) AS "Value"
                """).SingleAsync(cancellationToken);
        }

        var entity = new FeedbackEntity
        {
            Title = query.Title,
            FeedbackType = TypeParse(query.Type),
            Content = query.Content,
            Email = query.Email,
            Phone = query.Phone,
            FilledUsername = query.FilledUsername,
            AuthorizedUserId = query.AuthorizedUserId,
        };

        await _marsDbContext.Feedbacks.AddAsync(entity, cancellationToken);
        await _marsDbContext.SaveChangesAsync(cancellationToken);

        return entity.Id;
    }

    EFeedbackType TypeParse(string type) => Enum.Parse<EFeedbackType>(type);

    public async Task Update(UpdateFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        if (_marsDbContext.Database.IsNpgsql())
        {
            var kind = (int)TypeParse(query.Type);
            var updated = await _marsDbContext.Database.SqlQuery<bool>($"""
                SELECT cms.update_feedback_type({query.Id}, {kind}) AS "Value"
                """).SingleAsync(cancellationToken);
            if (!updated) throw new NotFoundException();
            return;
        }

        var entity = await _marsDbContext.Feedbacks.FirstOrDefaultAsync(s => s.Id == query.Id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        _marsDbContext.Entry(entity).CurrentValues.SetValues(new
        {
            FeedbackType = TypeParse(query.Type),
        });
        entity.ModifiedAt = DateTimeOffset.Now;

        await _marsDbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (_marsDbContext.Database.IsNpgsql())
        {
            if (await DeleteFeedbacksAsync([id], cancellationToken) == 0) throw new NotFoundException();
            return;
        }

        var entity = await _marsDbContext.Feedbacks.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        _marsDbContext.Remove(entity);
        await _marsDbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> MarkRead(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (_marsDbContext.Database.IsNpgsql())
            return await _marsDbContext.Database.SqlQuery<bool?>($"""
                SELECT cms.mark_feedback_read({id}) AS "Value"
                """).SingleAsync(cancellationToken) ?? throw new NotFoundException();

        var entity = await _marsDbContext.Feedbacks.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        if (entity.IsRead) return false;

        entity.IsRead = true;
        entity.ModifiedAt = DateTimeOffset.Now;

        await _marsDbContext.SaveChangesAsync(cancellationToken);
        return true;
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

    private IQueryable<FeedbackEntity> ListAllInternal(ListAllFeedbackQuery query)
    {
        return _listAllQuery.AsNoTracking()
                            .Where(s => (query.Ids == null || query.Ids.Contains(s.Id)));
    }

    public async Task<IReadOnlyCollection<FeedbackSummary>> ListAll(ListAllFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var list = ListAllInternal(query);

        return (await list.ToListAsync(cancellationToken)).ToSummaryList();
    }

    public async Task<IReadOnlyCollection<FeedbackDetail>> ListAllDetail(ListAllFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var list = ListAllInternal(query).Include(s => s.AuthorizedUser);

        return (await list.ToListAsync(cancellationToken)).ToDetailList();
    }

    public async Task<ListDataResult<FeedbackSummary>> List(ListFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = _listAllQuery.AsNoTracking()
            .Where(s => query.IsRead == null || s.IsRead == query.IsRead)
            .Where(s => query.Search == null
                                    || (EF.Functions.ILike(s.Email!, $"%{query.Search}%")
                                        || EF.Functions.ILike(s.Title, $"%{query.Search}%")));

        var list = await queryable.ToListDataResult(query, cancellationToken);

        return list.ToMap(FeedbackMapping.ToSummaryList);
    }

    public async Task<PagingResult<FeedbackSummary>> ListTable(ListFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = _listAllQuery.AsNoTracking()
            .Where(s => query.IsRead == null || s.IsRead == query.IsRead)
            .Where(s => query.Search == null
                                    || (EF.Functions.ILike(s.Email!, $"%{query.Search}%")
                                        || EF.Functions.ILike(s.Title, $"%{query.Search}%")));

        var list = await queryable.ToPagingResult(query, cancellationToken);

        return list.ToMap(FeedbackMapping.ToSummaryList);
    }

    public Task<int> DeleteMany(DeleteManyFeedbackQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return _marsDbContext.Database.IsNpgsql()
            ? DeleteFeedbacksAsync(query.Ids.ToArray(), cancellationToken)
            : _marsDbContext.Feedbacks.Where(s => query.Ids.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken);
    }

    private Task<int> DeleteFeedbacksAsync(Guid[] ids, CancellationToken cancellationToken)
        => _marsDbContext.Database.SqlQuery<int>($"""
            SELECT cms.delete_feedbacks({ids}) AS "Value"
            """).SingleAsync(cancellationToken);
}
