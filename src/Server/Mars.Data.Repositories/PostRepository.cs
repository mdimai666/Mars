using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Cms.Contracts.MetaFields;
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

internal class PostRepository : IPostRepository
{
    private readonly MarsDbContext _marsDbContext;
    private bool _disposed;

    IQueryable<PostEntity> _listAllQuery => _marsDbContext.Posts.OrderByDescending(s => s.CreatedAt);

    public PostRepository(MarsDbContext marsDbContext)
    {
        _marsDbContext = marsDbContext;
    }

    public async Task<PostSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await _marsDbContext.Posts.AsNoTracking()
                                        .Include(s => s.PostType)
                                        .Include(s => s.PostStatus)
                                        .Include(s => s.User)
                                        .FirstOrDefaultAsync(s => s.Id == id, cancellationToken))
                                        ?.ToSummary();

    IQueryable<PostEntity> InternalDetail => _marsDbContext.Posts.AsNoTracking()
                                        .Include(s => s.PostType)
                                        .Include(s => s.PostStatus)
                                        .Include(s => s.User)
                                        .Include(s => s.MetaValues!)
                                            .ThenInclude(s => s.MetaField)
                                        .Include(s => s.Categories);

    public async Task<PostDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadDetailAsync(InternalDetail.Where(post => post.Id == id), cancellationToken))?.ToDetail();

    // Регистронезависимое сравнение через lower() вместо ILike: только так планировщик
    // PostgreSQL берёт выражение-индекс ix_posts_post_type_id_slug_lower (ILike остаётся seq scan'ом).
#pragma warning disable CA1862, CA1304, CA1311 // Сравнение выполняется в PostgreSQL как lower(slug) = lower(@p),
    // а не в .NET: рекомендации анализатора (string.Equals(StringComparison), ToLower(CultureInfo))
    // не транслируются Npgsql в SQL (проверено: 500 в интеграционных тестах).
    public async Task<PostDetail?> GetDetailBySlug(string slug, string type, CancellationToken cancellationToken)
#pragma warning disable RCS1155 // Use StringComparison when comparing strings
        => (await ReadDetailAsync(InternalDetail.Where(s => s.PostType.TypeName == type
            && s.Slug.ToLower() == slug.ToLower()), cancellationToken))?.ToDetail();
#pragma warning restore RCS1155 // Use StringComparison when comparing strings
#pragma warning restore CA1862, CA1304, CA1311

    public async Task<PostEditDetail?> GetPostEditDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadDetailAsync(InternalDetail.Where(post => post.Id == id), cancellationToken, retainUnresolvedReferences: true))?.ToEditDetail();

    private async Task<PostEntity?> ReadDetailAsync(
        IQueryable<PostEntity> query, CancellationToken cancellationToken, bool retainUnresolvedReferences = false)
    {
        var post = await query.FirstOrDefaultAsync(cancellationToken);
        if (post is not null)
            await ReadStoredMetaValuesAsync([post], cancellationToken, retainUnresolvedReferences);
        return post;
    }

    private async Task ReadStoredMetaValuesAsync(
        IEnumerable<PostEntity> posts, CancellationToken cancellationToken, bool retainUnresolvedReferences = false)
    {
        if (!_marsDbContext.Database.IsNpgsql()) return;

        foreach (var group in posts.GroupBy(post => post.PostTypeId))
        {
            var values = group.SelectMany(post => post.MetaValues!)
                .Where(value => value.MetaField?.PostTypeId == group.Key)
                .ToArray();
            var required = await PostScalarStorage.RequiredFieldIdsAsync(_marsDbContext,
                values.Where(value => PostScalarStorage.CanMapRequired(
                        (MetaFieldType)value.MetaField!.Type, value.MetaField.IsNullable, value.MetaField.IsMultiple))
                    .Select(value => value.MetaFieldId).Distinct().ToArray(), cancellationToken);
            var metaValues = values
                .Where(value => PostScalarStorage.IsMapped(value.MetaField!) || required.Contains(value.MetaFieldId))
                .GroupBy(value => (value.PostId, value.MetaFieldId))
                .Select(values => values.OrderBy(value => value.Index).ThenBy(value => value.Id).First())
                .ToArray();
            if (metaValues.Length != 0)
            {
                var postIds = metaValues.Select(value => value.PostId).Distinct().ToArray();
                var fieldIds = metaValues.Select(value => value.MetaFieldId).Distinct().ToArray();
                var stored = await PostScalarStorage.Query(_marsDbContext, group.Key, fieldIds, postIds)
                    .ToDictionaryAsync(value => (value.PostId, value.FieldId), cancellationToken);
                foreach (var value in metaValues)
                    PostScalarStorage.Apply(value, stored.GetValueOrDefault((value.PostId, value.MetaFieldId)));
            }

            var listFields = values.Select(value => value.MetaField!)
                .Where(field => PostScalarStorage.IsListMapped((MetaFieldType)field.Type, field.IsMultiple))
                .DistinctBy(field => field.Id).ToDictionary(field => field.Id);
            if (listFields.Count != 0)
                await ReplaceScalarListsAsync(group, listFields, cancellationToken);

            var choiceFields = values.Select(value => value.MetaField!)
                .Where(field => PostChoiceStorage.IsMapped((MetaFieldType)field.Type))
                .DistinctBy(field => field.Id).ToDictionary(field => field.Id);
            if (choiceFields.Count != 0)
                await ReplaceChoicesAsync(group, choiceFields, cancellationToken);

            var references = values.Where(value =>
                PostReferenceStorage.IsMapped((MetaFieldType)value.MetaField!.Type, value.MetaField.ModelName)).ToArray();
            if (references.Length != 0)
            {
                var stored = await PostReferenceStorage.Query(_marsDbContext, group.Key,
                        references.Select(value => value.MetaFieldId).Distinct().ToArray(),
                        group.Select(post => post.Id).ToArray())
                    .ToDictionaryAsync(value => value.ValueId, value => value.TargetId, cancellationToken);
                foreach (var reference in references)
                {
                    if (stored.TryGetValue(reference.Id, out var targetId))
                        reference.ModelId = targetId;
                    else if (!retainUnresolvedReferences)
                        reference.ModelId = null;
                }
            }
        }
    }

    private async Task ReplaceScalarListsAsync(
        IGrouping<Guid, PostEntity> posts, Dictionary<Guid, MetaFieldEntity> fields, CancellationToken cancellationToken)
    {
        var items = await PostScalarStorage.QueryList(_marsDbContext, posts.Key, fields.Keys.ToArray(),
                posts.Select(post => post.Id).ToArray())
            .OrderBy(item => item.Index).ThenBy(item => item.ValueId).ToListAsync(cancellationToken);
        var replacements = items.Select(item =>
        {
            var field = fields[item.FieldId];
            var value = new PostMetaValueEntity
            {
                Id = item.ValueId!.Value, PostId = item.PostId, MetaFieldId = field.Id,
                MetaField = field, Index = item.Index, Type = field.Type,
            };
            PostScalarStorage.Apply(value, item);
            return value;
        });
        ReplaceMetaValues(posts, fields, replacements);
    }

    private async Task ReplaceChoicesAsync(
        IGrouping<Guid, PostEntity> posts, Dictionary<Guid, MetaFieldEntity> fields, CancellationToken cancellationToken)
    {
        var items = await PostChoiceStorage.Query(_marsDbContext, posts.Key, fields.Keys.ToArray(),
                posts.Select(post => post.Id).ToArray())
            .OrderBy(item => item.Index).ThenBy(item => item.ValueId).ToListAsync(cancellationToken);
        var replacements = items.Select(item =>
        {
            var field = fields[item.FieldId];
            return new PostMetaValueEntity
            {
                Id = item.ValueId, PostId = item.PostId, MetaFieldId = field.Id,
                MetaField = field, Index = item.Index, Type = field.Type,
                VariantId = item.VariantId, VariantsIds = item.VariantsIds,
                StringShort = field.Variants.FirstOrDefault(variant => variant.Id == item.VariantId)?.Key,
            };
        });
        ReplaceMetaValues(posts, fields, replacements);
    }

    private static void ReplaceMetaValues(
        IEnumerable<PostEntity> posts, Dictionary<Guid, MetaFieldEntity> fields, IEnumerable<PostMetaValueEntity> replacements)
    {
        var byPost = replacements.ToLookup(item => item.PostId);
        foreach (var post in posts)
        {
            var values = post.MetaValues!;
            foreach (var legacy in values.Where(value => fields.ContainsKey(value.MetaFieldId)).ToArray())
                values.Remove(legacy);
            foreach (var item in byPost[post.Id])
                values.Add(item);
        }
    }

    public async Task<Guid> Create(CreatePostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        if (_marsDbContext.Database.IsNpgsql())
            return await PostCommands.CreateAsync(_marsDbContext, query, cancellationToken);

        var postType = await _marsDbContext.PostTypes.Include(s => s.Statuses)
                                                     .FirstAsync(s => s.TypeName == query.Type);

        var entity = query.ToEntity(postType);

        await _marsDbContext.Posts.AddAsync(entity, cancellationToken);
        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);
        _marsDbContext.Entry(entity).State = EntityState.Detached;

        return entity.Id;
    }

    public async Task Update(UpdatePostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        if (_marsDbContext.Database.IsNpgsql())
        {
            await PostCommands.UpdateAsync(_marsDbContext, query, cancellationToken);
            return;
        }

        var entity = await _marsDbContext.Posts.Include(s => s.PostType)
                                                    .ThenInclude(s => s!.Statuses)
                                                .Include(s => s.MetaValues!)
                                                    .ThenInclude(s => s.MetaField)
                                                .Include(s => s.PostPostCategories)
                                                .FirstOrDefaultAsync(s => s.Id == query.Id, cancellationToken)
                                                ?? throw new NotFoundException();

        entity.UpdateEntity(query);

        if (query.MetaValues is not null)
        {
            MetaValuesTools.ModifyMetaValues(_marsDbContext, entity.MetaValues!, query.MetaValues, entity.ModifiedAt!.Value);
        }

        var targetType = entity.PostType!;
        if (targetType.TypeName != query.Type)
        {
            targetType = await _marsDbContext.PostTypes.Include(s => s.Statuses)
                                                       .FirstAsync(s => s.TypeName == query.Type);
            entity.PostTypeId = targetType.Id;
        }
        entity.StatusId = PostMapping.ResolveStatusId(targetType, query.Status);

        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);
        _marsDbContext.Entry(entity).State = EntityState.Detached;
    }

    public async Task UpsertMetaValuesAsync(IReadOnlyCollection<PostMetaValueUpsert> items, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(items, nameof(items));
        if (items.Count == 0) return;

        var postIds = items.Select(s => s.PostId).Distinct().ToList();
        var posts = await _marsDbContext.Posts
            .Include(s => s.MetaValues)
            .Where(s => postIds.Contains(s.Id))
            .ToListAsync(cancellationToken);

        var fieldIds = items.Select(s => s.MetaField.Id).Distinct().ToList();
        var fields = await _marsDbContext.MetaFields
            .Where(s => fieldIds.Contains(s.Id))
            .ToDictionaryAsync(s => s.Id, cancellationToken);

        foreach (var item in items)
        {
            var post = posts.FirstOrDefault(s => s.Id == item.PostId)
                ?? throw new NotFoundException($"post '{item.PostId}' not found");
            var field = fields[item.MetaField.Id];

            var row = post.MetaValues!.Where(v => v.MetaFieldId == field.Id)
                                      .OrderBy(v => v.Index)
                                      .FirstOrDefault();

            if (row is null)
            {
                row = new PostMetaValueEntity
                {
                    Id = Guid.NewGuid(),
                    PostId = post.Id,
                    MetaFieldId = field.Id,
                    Type = field.Type,
                    Index = 0,
                    CreatedAt = DateTimeOffset.Now,
                };
                post.MetaValues.Add(row);
                await _marsDbContext.PostMetaValues.AddAsync(row, cancellationToken);
            }

            row.Set(field, item.Value);
            row.ModifiedAt = DateTimeOffset.Now;
        }

        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (_marsDbContext.Database.IsNpgsql())
        {
            await PostCommands.DeleteAsync(_marsDbContext, id, cancellationToken);
            return;
        }

        var entity = await _marsDbContext.Posts.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        _marsDbContext.Remove(entity);
        await PostScalarStorage.SaveChangesAsync(_marsDbContext, cancellationToken);
    }

    public async Task<int> DeleteMany(DeleteManyPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        if (_marsDbContext.Database.IsNpgsql())
            return await PostCommands.DeleteAsync(_marsDbContext, query.Ids.ToArray(), expectedVersion: null, cancellationToken);


        try
        {
            return await _marsDbContext.Posts.Where(s => query.Ids.Contains(s.Id)).ExecuteDeleteAsync(cancellationToken);
        }
        catch (Exception error) when (PostReferenceStorage.ValidationError(error) is { } validation)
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

    private IQueryable<PostEntity> ListAllInternal(ListAllPostQuery query)
    {
        return _listAllQuery.AsNoTracking()
                            .Include(s => s.PostType)
                            .Include(s => s.PostStatus)
                            .Include(s => s.User)
                            .Where(s => (query.Ids == null || query.Ids.Contains(s.Id))
                                        && (query.Type == null || s.PostType.TypeName == query.Type));
    }

    public async Task<IReadOnlyCollection<PostSummary>> ListAll(ListAllPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var list = ListAllInternal(query);

        return (await list.ToListAsync(cancellationToken)).ToSummaryList();
    }

    public async Task<IReadOnlyCollection<PostDetail>> ListAllDetail(ListAllPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var list = ListAllInternal(query).Include(s => s.MetaValues!)
                                            .ThenInclude(s => s.MetaField)
                                        .Include(s => s.Categories);

        var posts = await list.ToListAsync(cancellationToken);
        await ReadStoredMetaValuesAsync(posts, cancellationToken);
        return posts.ToDetailList();
    }

    async Task<IQueryable<PostEntity>> ListFilterQueryAsync(ListPostQuery query, CancellationToken cancellationToken)
    {
        var q = _listAllQuery.AsNoTracking()
                            .Include(s => s.PostType)
                            .Include(s => s.PostStatus)
                            .Include(s => s.User)
                            .Where(s => query.Type == null || s.PostType.TypeName == query.Type);

        if (query.Ids is { Count: > 0 })
            q = q.Where(s => query.Ids.Contains(s.Id));

        if (query.CategoryId is not null)
        {
            q = q.Include(s => s.Categories);
            if (query.FilterIncludeDescendantsCategories)
                q = q.Where(s => s.Categories!.Any(x => x.Path.Contains(query.CategoryId.ToString()!)));
            else
                q = q.Where(s => s.Categories!.Any(x => x.Id == query.CategoryId));
        }
        else if (query.IncludeCategory) q = q.Include(s => s.Categories);

        q = q.Where(s => query.Search == null
                        || (EF.Functions.ILike(s.Id.ToString(), query.Search)
                            || EF.Functions.ILike(s.Slug, $"%{query.Search}%")
                            || EF.Functions.ILike(s.Title, $"%{query.Search}%")));

        return await ApplyGridFiltersAsync(q, query, cancellationToken);
    }

    /// <summary>Фильтры колонок грида: базовые колонки + значения мета-полей</summary>
    async Task<IQueryable<PostEntity>> ApplyGridFiltersAsync(IQueryable<PostEntity> q, ListPostQuery query, CancellationToken cancellationToken)
    {
        if (query.Filters is not { Count: > 0 }) return q;

        Dictionary<string, MetaFieldEntity>? metaFields = null;
        HashSet<Guid>? requiredFields = null;

        foreach (var filter in query.Filters)
        {
            if (string.IsNullOrEmpty(filter.Key) || string.IsNullOrEmpty(filter.Op)) continue;

            switch (filter.Key)
            {
                case PostTypeGridConstants.Title when filter.Op == PostGridFilterOps.Contains && !string.IsNullOrWhiteSpace(filter.Value):
                    var titlePattern = $"%{filter.Value.Trim()}%";
                    q = q.Where(p => EF.Functions.ILike(p.Title, titlePattern));
                    break;

                case PostTypeGridConstants.Author when filter.Op == PostGridFilterOps.Contains && !string.IsNullOrWhiteSpace(filter.Value):
                    var authorPattern = $"%{filter.Value.Trim()}%";
                    q = q.Where(p => p.User != null && EF.Functions.ILike(p.User.UserName!, authorPattern));
                    break;

                case PostTypeGridConstants.CreatedAt when DateTimeOffset.TryParse(filter.Value, out var date):
                    q = filter.Op == PostGridFilterOps.Gte ? q.Where(p => p.CreatedAt >= date)
                      : filter.Op == PostGridFilterOps.Lte ? q.Where(p => p.CreatedAt <= date)
                      : q;
                    break;

                case PostTypeGridConstants.Status when filter.Op == PostGridFilterOps.In && filter.Values is { Length: > 0 } statusSlugs:
                    q = q.Where(p => p.PostStatus != null && statusSlugs.Contains(p.PostStatus.Slug));
                    break;

                case PostTypeGridConstants.Categories:
                    // у страницы собственный фильтр по категориям (CategoryId) — здесь не дублируем
                    break;

                default:
                    // колонка мета-поля — нужен тип поста, чтобы найти поле по ключу
                    if (query.Type is null) break;

                    metaFields ??= await _marsDbContext.MetaFields
                        .Where(f => f.PostType.TypeName == query.Type)
                        .ToDictionaryAsync(f => f.Key, cancellationToken);

                    if (!metaFields.TryGetValue(filter.Key, out var field)) break;

                    if (_marsDbContext.Database.IsNpgsql() && PostReferenceStorage.IsMapped((MetaFieldType)field.Type, field.ModelName))
                    {
                        q = ApplyReferenceFilter(q, field, filter);
                        break;
                    }

                    if (_marsDbContext.Database.IsNpgsql() && PostChoiceStorage.IsMapped((MetaFieldType)field.Type))
                    {
                        q = ApplyChoiceFilter(q, field, filter);
                        break;
                    }

                    if (_marsDbContext.Database.IsNpgsql()
                        && PostScalarStorage.CanMapRequired((MetaFieldType)field.Type, field.IsNullable, field.IsMultiple))
                    {
                        requiredFields ??= await PostScalarStorage.RequiredFieldIdsAsync(_marsDbContext,
                            metaFields.Values.Where(value => PostScalarStorage.CanMapRequired(
                                    (MetaFieldType)value.Type, value.IsNullable, value.IsMultiple))
                                .Select(value => value.Id).ToArray(), cancellationToken);
                    }

                    var isScalarList = PostScalarStorage.IsListMapped((MetaFieldType)field.Type, field.IsMultiple);
                    if (_marsDbContext.Database.IsNpgsql()
                        && (isScalarList || PostScalarStorage.IsMapped(field) || requiredFields?.Contains(field.Id) == true))
                    {
                        var values = isScalarList
                            ? PostScalarStorage.QueryList(_marsDbContext, field.PostTypeId!.Value, [field.Id])
                            : PostScalarStorage.Query(_marsDbContext, field.PostTypeId!.Value, [field.Id]);
                        var populatedIds = values.Where(value => value.HasValue).Select(value => value.PostId);
                        q = filter.Op switch
                        {
                            PostGridFilterOps.Empty => q.Where(post => !populatedIds.Contains(post.Id)),
                            PostGridFilterOps.NotEmpty => q.Where(post => populatedIds.Contains(post.Id)),
                            _ => ApplyScalarValueFilter(q, values, field.Type, filter),
                        };
                        break;
                    }

                    // Для диапазона Decimal отбираем ID один раз на границу вместо поиска EAV для каждого поста.
                    // У множественного поля нижнюю и верхнюю границы могут удовлетворять разные строки.
                    if (field.Type == EMetaFieldType.Decimal && filter.Op is PostGridFilterOps.Gte or PostGridFilterOps.Lte)
                    {
                        var postIds = _marsDbContext.PostMetaValues.Where(v => v.MetaFieldId == field.Id)
                            .Where(PostGridMetaFilterExpressions.ValueCondition(field.Type, filter))
                            .GroupBy(v => v.PostId).Select(g => g.Key);
                        q = q.Where(p => postIds.Contains(p.Id));
                        break;
                    }

                    q = q.Where(PostGridMetaFilterExpressions.Build(field.Id, field.Type, filter));
                    break;
            }
        }

        return q;
    }

    private IQueryable<PostEntity> ApplyReferenceFilter(IQueryable<PostEntity> posts, MetaFieldEntity field, PostGridFilter filter)
    {
        var references = PostReferenceStorage.Query(_marsDbContext, field.PostTypeId!.Value, [field.Id]);
        if (filter.Op is PostGridFilterOps.Empty or PostGridFilterOps.NotEmpty)
        {
            var populated = references.Select(reference => reference.PostId);
            return filter.Op == PostGridFilterOps.Empty
                ? posts.Where(post => !populated.Contains(post.Id))
                : posts.Where(post => populated.Contains(post.Id));
        }

        if (filter.Op == PostGridFilterOps.In && filter.Values is { Length: > 0 })
        {
            var targets = filter.Values.Select(value => Guid.TryParse(value, out var id) ? id : (Guid?)null)
                .Where(id => id.HasValue).Select(id => id!.Value).ToArray();
            var matches = references.Where(reference => targets.Contains(reference.TargetId)).Select(reference => reference.PostId);
            return posts.Where(post => matches.Contains(post.Id));
        }

        return posts.Where(_ => false);
    }

    private IQueryable<PostEntity> ApplyChoiceFilter(IQueryable<PostEntity> posts, MetaFieldEntity field, PostGridFilter filter)
    {
        var typeId = field.PostTypeId!.Value;
        if (filter.Op is PostGridFilterOps.Empty or PostGridFilterOps.NotEmpty)
        {
            var populated = PostChoiceStorage.Query(_marsDbContext, typeId, [field.Id])
                .Where(choice => choice.VariantId.HasValue || choice.VariantsIds.Length > 0)
                .Select(choice => choice.PostId);
            return filter.Op == PostGridFilterOps.Empty
                ? posts.Where(post => !populated.Contains(post.Id))
                : posts.Where(post => populated.Contains(post.Id));
        }

        if (filter.Op == PostGridFilterOps.In && filter.Values is { Length: > 0 })
        {
            var ids = filter.Values.Select(value => Guid.TryParse(value, out var id) ? id : (Guid?)null)
                .Where(id => id.HasValue).Select(id => id!.Value).ToArray();
            var selected = PostChoiceStorage.FindSelectedPosts(_marsDbContext, typeId, field.Id, ids);
            return posts.Where(post => selected.Contains(post.Id));
        }

        if (field.Type == EMetaFieldType.Select && filter.Op is PostGridFilterOps.Eq or PostGridFilterOps.Contains
            && !string.IsNullOrWhiteSpace(filter.Value))
        {
            var selected = PostChoiceStorage.FindPostsByKey(
                _marsDbContext, typeId, field.Id, filter.Value.Trim(), filter.Op == PostGridFilterOps.Contains);
            return posts.Where(post => selected.Contains(post.Id));
        }

        return posts.Where(_ => false);
    }

    private async Task<IQueryable<PostEntity>> ApplySortingAsync(
        IQueryable<PostEntity> queryable, ListPostQuery query, CancellationToken cancellationToken)
    {
        if (query.Sort.IsNullOrEmpty()) return queryable;

        var sortColumnName = query.Sort.TrimStart('-');
        var desc = query.Sort.StartsWith('-');
        if (sortColumnName.StartsWith(PostTypeGridConstants.MetaSortPrefix, StringComparison.Ordinal))
        {
            var key = sortColumnName[PostTypeGridConstants.MetaSortPrefix.Length..];
            var field = query.Type is null || !_marsDbContext.Database.IsNpgsql() ? null
                : await _marsDbContext.MetaFields.AsNoTracking().FirstOrDefaultAsync(f =>
                    f.PostType!.TypeName == query.Type && f.Key == key, cancellationToken);
            if (field is null || !PostScalarStorage.IsMapped(field))
                return queryable.OrderByDescending(post => post.CreatedAt).ThenBy(post => post.Id);

            var values = PostScalarStorage.Query(_marsDbContext, field.PostTypeId!.Value, [field.Id]);
            return field.Type switch
            {
                EMetaFieldType.Bool => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<bool?> { PostId = v.PostId, Value = v.Bool }), desc),
                EMetaFieldType.Int => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<int?> { PostId = v.PostId, Value = v.Int }), desc),
                EMetaFieldType.Long => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<long?> { PostId = v.PostId, Value = v.Long }), desc),
                EMetaFieldType.Float => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<double?> { PostId = v.PostId, Value = v.Float }), desc),
                EMetaFieldType.Decimal => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<decimal?> { PostId = v.PostId, Value = v.Decimal }), desc),
                EMetaFieldType.DateTime => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<DateTime?> { PostId = v.PostId, Value = v.DateTime }), desc),
                EMetaFieldType.String => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<string?> { PostId = v.PostId, Value = v.StringShort }), desc),
                _ => OrderByScalar(queryable, values.Select(v => new ScalarSortValue<string?> { PostId = v.PostId, Value = v.StringText }), desc),
            };
        }

        if (sortColumnName.Equals(nameof(PostListItemResponse.Categories), StringComparison.OrdinalIgnoreCase))
        {
            queryable = desc
                        ? queryable.OrderByDescending(s => s.Categories!.FirstOrDefault().Slug)
                        : queryable.OrderBy(s => s.Categories!.FirstOrDefault().Slug);
        }
        else if (sortColumnName.Equals(nameof(PostListItemResponse.Author), StringComparison.OrdinalIgnoreCase))
        {
            queryable = desc
                        ? queryable.OrderByDescending(s => s.User.UserName)
                        : queryable.OrderBy(s => s.User.UserName);
        }
        else if (sortColumnName.Equals(nameof(PostListItemResponse.Status), StringComparison.OrdinalIgnoreCase))
        {
            queryable = desc
                        ? queryable.OrderByDescending(s => s.PostStatus!.Slug)
                        : queryable.OrderBy(s => s.PostStatus!.Slug);
        }
        else
        {
            queryable = queryable.OrderBySortStringParam(query.Sort);
        }
        return queryable;
    }

    private static IQueryable<PostEntity> ApplyScalarValueFilter(
        IQueryable<PostEntity> posts, IQueryable<PostScalarStorage> values, EMetaFieldType fieldType, PostGridFilter filter)
    {
        var ids = values.Where(PostGridMetaFilterExpressions.ValueCondition<PostScalarStorage>(fieldType, filter))
            .Select(value => value.PostId);
        return posts.Where(post => ids.Contains(post.Id));
    }

    private sealed class ScalarSortValue<T>
    {
        public Guid PostId { get; init; }
        public required T Value { get; init; }
    }

    private static IQueryable<PostEntity> OrderByScalar<T>(
        IQueryable<PostEntity> posts, IQueryable<ScalarSortValue<T>> values, bool descending)
    {
        var joined = from post in posts
                     join value in values on post.Id equals value.PostId into postValues
                     from value in postValues.DefaultIfEmpty()
                     select new { Post = post, value.Value };
        var nullsLast = joined.OrderBy(row => row.Value == null);
        return (descending ? nullsLast.ThenByDescending(row => row.Value) : nullsLast.ThenBy(row => row.Value))
            .ThenBy(row => row.Post.Id)
            .Select(row => row.Post);
    }

    public async Task<ListDataResult<PostSummary>> List(ListPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = await ListFilterQueryAsync(query, cancellationToken);
        queryable = await ApplySortingAsync(queryable, query, cancellationToken);

        // В сводке только одна коллекция. SplitQuery повторил бы фильтрацию страницы ради категорий.
        return await queryable.AsSingleQuery()
            .SelectSummary(query.IncludeCategory || query.CategoryId != null)
            .ToListDataResult(query with { Sort = null }, cancellationToken);
    }

    public async Task<PagingResult<PostSummary>> ListTable(ListPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = await ListFilterQueryAsync(query, cancellationToken);
        queryable = await ApplySortingAsync(queryable, query, cancellationToken);

        return await queryable.AsSingleQuery()
            .SelectSummary(query.IncludeCategory || query.CategoryId != null)
            .ToPagingResult(query with { Sort = null }, cancellationToken);
    }

    public async Task<ListDataResult<PostDetail>> ListDetail(ListPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        IQueryable<PostEntity> queryable = (await ListFilterQueryAsync(query, cancellationToken)).Include(s => s.MetaValues!).ThenInclude(s => s.MetaField)
                                                                .Include(s => s.Categories);
        queryable = await ApplySortingAsync(queryable, query, cancellationToken);

        var list = await queryable.ToListDataResult(query with { Sort = null }, cancellationToken);

        await ReadStoredMetaValuesAsync(list.Items, cancellationToken);
        return list.ToMap(PostMapping.ToDetailList);
    }

    public async Task<PagingResult<PostDetail>> ListTableDetail(ListPostQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        IQueryable<PostEntity> queryable = (await ListFilterQueryAsync(query, cancellationToken)).Include(s => s.MetaValues!).ThenInclude(s => s.MetaField)
                                                                .Include(s => s.Categories);
        queryable = await ApplySortingAsync(queryable, query, cancellationToken);

        var list = await queryable.ToPagingResult(query with { Sort = null }, cancellationToken);

        await ReadStoredMetaValuesAsync(list.Items, cancellationToken);
        return list.ToMap(PostMapping.ToDetailList);
    }

    //============================
    //Extra methods
    public async Task<PostDetailWithType?> PostDetailWithType(Guid id, CancellationToken cancellationToken)
        => (await ReadDetailAsync(InternalDetail.Include(s => s.PostType).ThenInclude(s => s.MetaFields)
            .Where(post => post.Id == id), cancellationToken))?.ToDetailWithType();

    public Task<bool> ExistAsync(Guid id, CancellationToken cancellationToken)
                        => _marsDbContext.Posts.AsNoTracking().AnyAsync(s => s.Id == id, cancellationToken);

    public Task<bool> ExistAsync(string typeName, string slug, CancellationToken cancellationToken)
#pragma warning disable RCS1155 // Use StringComparison when comparing strings
                        => _marsDbContext.Posts.AsNoTracking().Include(s => s.PostType).AnyAsync(s => s.PostType.TypeName == typeName && s.Slug.ToLower() == slug.ToLower(), cancellationToken);
#pragma warning restore RCS1155 // Use StringComparison when comparing strings

    // Тот же lower() что и в ExistAsync/GetDetailBySlug — иначе планировщик не берёт ix_posts_post_type_id_slug_lower.
#pragma warning disable CA1862, CA1304, CA1311
    public Task<bool> SlugOccupiedAsync(string typeName, string slug, Guid? exceptId, CancellationToken cancellationToken)
    {
#pragma warning disable RCS1155 // Use StringComparison when comparing strings
        var query = _marsDbContext.Posts.AsNoTracking()
                                    .Where(s => s.PostType.TypeName == typeName && s.Slug.ToLower() == slug.ToLower());
#pragma warning restore RCS1155 // Use StringComparison when comparing strings

        if (exceptId is Guid id) query = query.Where(s => s.Id != id);

        return query.AnyAsync(cancellationToken);
    }
#pragma warning restore CA1862, CA1304, CA1311

    public Task<int> CountByTypeAsync(Guid postTypeId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        return _marsDbContext.Posts.AsNoTracking()
                                   .CountAsync(s => s.PostTypeId == postTypeId, cancellationToken);
    }

    public async Task<PostDetail?> GetFirstByTypeAsync(string typeName, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(typeName, nameof(typeName));

        return (await ReadDetailAsync(InternalDetail
                    .Where(s => s.PostType.TypeName == typeName)
                    .OrderBy(s => s.CreatedAt), cancellationToken))?.ToDetail();
    }

}
