using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Common;
using Mars.Data.Contexts;
using Mars.Data.Repositories.Helpers;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories;

internal class PostRepository(MarsDbContext marsDbContext) : IPostRepository
{
    private bool _disposed;

    public async Task<PostSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await PostReads.ReadAsync(marsDbContext, id, null, null, false, cancellationToken))?.ToSummary();

    public async Task<PostDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await PostReads.ReadAsync(marsDbContext, id, null, null, true, cancellationToken))?.ToDetail();

    public async Task<PostDetail?> GetDetailBySlug(string slug, string type, CancellationToken cancellationToken)
        => (await PostReads.ReadAsync(marsDbContext, null, type, slug, true, cancellationToken))?.ToDetail();

    public async Task<(PostEditDetail Post, PostTypeDetail Type)?> GetPostEditForm(Guid id, CancellationToken cancellationToken)
    {
        var form = await PostReads.ReadFormAsync(marsDbContext, id, cancellationToken);
        return form is null ? null : (form.ToEditDetail(), PostTypeDefinitions.ReadDetail(form.TypeDefinition.GetRawText()));
    }

    public async Task<PostEditDetail?> GetPostEditDetail(Guid id, CancellationToken cancellationToken)
        => (await PostReads.ReadFormAsync(marsDbContext, id, cancellationToken))?.ToEditDetail();

    public Task<Guid> Create(CreatePostQuery query, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query);
        return PostCommands.CreateAsync(marsDbContext, query, cancellationToken);
    }

    public Task<long> Update(UpdatePostQuery query, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query);
        return PostCommands.UpdateAsync(marsDbContext, query, cancellationToken);
    }

    public Task UpsertMetaValuesAsync(IReadOnlyCollection<PostMetaValueUpsert> items, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(items);
        return items.Count == 0 ? Task.CompletedTask : PostCommands.UpsertGeneratedValuesAsync(marsDbContext, items, cancellationToken);
    }

    public Task<int> DeleteMany(IReadOnlyDictionary<Guid, long> versions, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(versions);
        return PostCommands.DeleteAsync(marsDbContext, versions, cancellationToken);
    }

    protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose() => _disposed = true;

    public async Task<IReadOnlyCollection<PostSummary>> ListAll(ListAllPostQuery query, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var page = await PostReads.ListAllAsync(marsDbContext, query, false, cancellationToken);
        return page.Items.Select(post => post.ToReadSummary()).ToArray();
    }

    public async Task<IReadOnlyCollection<PostDetail>> ListAllDetail(ListAllPostQuery query, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var page = await PostReads.ListAllAsync(marsDbContext, query, true, cancellationToken);
        return page.Items.ToDetailList();
    }

    public async Task<ListDataResult<PostSummary>> List(ListPostQuery query, CancellationToken cancellationToken)
    {
        var page = await ReadPageAsync(query, false, cancellationToken);
        return new(page.Items.Select(post => post.ToReadSummary()).ToArray(), page.HasMore, page.Total);
    }

    public async Task<PagingResult<PostSummary>> ListTable(ListPostQuery query, CancellationToken cancellationToken)
    {
        var page = await ReadPageAsync(query, false, cancellationToken);
        return new(page.Items.Select(post => post.ToReadSummary()).ToArray(), query, page.HasMore, page.Total);
    }

    public async Task<ListDataResult<PostDetail>> ListDetail(ListPostQuery query, CancellationToken cancellationToken)
    {
        var page = await ReadPageAsync(query, true, cancellationToken);
        return new(page.Items.ToDetailList(), page.HasMore, page.Total);
    }

    public async Task<PagingResult<PostDetail>> ListTableDetail(ListPostQuery query, CancellationToken cancellationToken)
    {
        var page = await ReadPageAsync(query, true, cancellationToken);
        return new(page.Items.ToDetailList(), query, page.HasMore, page.Total);
    }

    private Task<PostReads.Page> ReadPageAsync(ListPostQuery query, bool detail, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query);
        return PostReads.ListAsync(marsDbContext, query, detail, cancellationToken);
    }

    public async Task<PostDetailWithType?> PostDetailWithType(Guid id, CancellationToken cancellationToken)
    {
        var form = await PostReads.ReadFormAsync(marsDbContext, id, cancellationToken);
        return form?.ToDetailWithType(PostTypeDefinitions.ReadDetail(form.TypeDefinition.GetRawText()));
    }

    public Task<bool> ExistAsync(Guid id, CancellationToken cancellationToken)
        => marsDbContext.Database.SqlQuery<bool>($"""
            SELECT cms.read_post(post_id => {id}, include_detail => false) IS NOT NULL AS "Value"
            """).SingleAsync(cancellationToken);

    public Task<bool> ExistAsync(string typeName, string slug, CancellationToken cancellationToken)
        => SlugOccupiedAsync(typeName, slug, null, cancellationToken);

    public Task<bool> SlugOccupiedAsync(string typeName, string slug, Guid? exceptId, CancellationToken cancellationToken)
        => marsDbContext.Database.SqlQuery<bool>($"""
            SELECT cms.post_slug_occupied({typeName}, {slug}, {exceptId}::uuid) AS "Value"
            """).SingleAsync(cancellationToken);

    public Task<int> CountByTypeAsync(Guid postTypeId, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return marsDbContext.Database.SqlQuery<int>($"""
            SELECT cms.count_posts_by_type({postTypeId}) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    public async Task<PostDetail?> GetFirstByTypeAsync(string typeName, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(typeName);
        return (await PostReads.ReadAsync(marsDbContext, null, typeName, null, true, cancellationToken))?.ToDetail();
    }
}
