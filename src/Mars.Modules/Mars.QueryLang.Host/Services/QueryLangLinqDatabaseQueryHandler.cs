using System.Collections;
using System.Reflection;
using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.PostCategoryTypes;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Core.Features;
using Mars.Data.Contexts;
using Mars.Core.Interfaces;
using Mars.Data.Repositories;
using Mars.QueryLang.Services;
using Mars.SiteEngine.Abstractions.Templators;
using Microsoft.EntityFrameworkCore;

namespace Mars.QueryLang.Host.Services;

public class QueryLangLinqDatabaseQueryHandler : IQueryLangLinqDatabaseQueryHandler
{
    private readonly MarsDbContext _marsDbContext;
    private readonly IMetaModelTypesLocator _metaModelTypesLocator;
    private readonly IMtoRelationMaterializer? _mtoRelationMaterializer;
    private readonly IPostQueryRepository _posts;
    private readonly IPostTypeRepository _postTypes;
    private readonly IPostCategoryRepository _categories;
    private readonly IPostCategoryTypeRepository _categoryTypes;
    private readonly IFeedbackRepository _feedback;
    private readonly INavMenuRepository _menus;
    private readonly PostMetadataRepository _metadata;

    public QueryLangLinqDatabaseQueryHandler(MarsDbContext MarsDbContext,
                                            IMetaModelTypesLocator metaModelTypesLocator,
                                            IPostQueryRepository posts,
                                            IPostTypeRepository postTypes,
                                            IPostCategoryRepository categories,
                                            IPostCategoryTypeRepository categoryTypes,
                                            IFeedbackRepository feedback,
                                            INavMenuRepository menus,
                                            PostMetadataRepository metadata,
                                            IMtoRelationMaterializer mtoRelationMaterializer)
    {
        _marsDbContext = MarsDbContext;
        _metaModelTypesLocator = metaModelTypesLocator;
        _mtoRelationMaterializer = mtoRelationMaterializer;
        _posts = posts;
        _postTypes = postTypes;
        _categories = categories;
        _categoryTypes = categoryTypes;
        _feedback = feedback;
        _menus = menus;
        _metadata = metadata;
    }

    public Task<object?> Handle(string linqExpression, XInterpreter ppt, CancellationToken cancellationToken)
    {
        return Handle(linqExpression, ppt, true, cancellationToken);
    }

    private async Task<object?> Handle(string linqExpression, XInterpreter ppt, bool autoCompleteWithList, CancellationToken cancellationToken)
    {
        if (linqExpression.StartsWith("Union(")) return await ExecuteUnionExpressions(linqExpression, ppt, cancellationToken);

        var efPropertyName = linqExpression.Trim().Split('.', 2)[0];

        var chains = TextHelper.ParseChainPairKeyValue(linqExpression);

        var resolveResult = _metaModelTypesLocator.ResolveEntityNameToSourceUri(efPropertyName);
        if (resolveResult is null)
            throw new InvalidOperationException($"ef entity '{efPropertyName}' or MetaType not found");

        var isMetaType = resolveResult.IsMetaType;
        var query = isMetaType
            ? await LoadMetaTypeAsync(resolveResult, cancellationToken)
            : await LoadRootAsync(resolveResult.MetaEntityModelType, linqExpression, cancellationToken);
        IDynamicQueryableObject instance = new EfStringQuery(query, ppt);
        object? result = instance;

        foreach (var (methodName, args) in chains)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (methodName == nameof(Queryable.Union))
            {
                if (isMetaType)
                {
                    throw new NotImplementedException("Union for metaTypes not work yet. Please use 'ef.Union(arr1,arr2) method. \nLike: 'posts = ef.Union(myType.Take(1),posts.Where(post.Slug=123))'");
                }

                var efExpression = await Handle(args, ppt, autoCompleteWithList: false, cancellationToken);
                var internalQuery = GetComposableQuery(efExpression);

                result = instance.InvokeMethodArgs(methodName, [internalQuery]);
            }
            else
            {
                result = instance.InvokeMethod(methodName, args);
            }
        }

        if (!autoCompleteWithList)
            return result;
        if (result is IQueryable or IDynamicQueryableObject)
            result = instance.InvokeMethod(nameof(EfStringQuery.ToList), "");

        if (isMetaType && _mtoRelationMaterializer is not null)
            await _mtoRelationMaterializer.FillAsync(resolveResult.EntityUri[1], EntityResults(result), cancellationToken);

        return result;
    }

    private static IEnumerable EntityResults(object? result)
    {
        if (result is PostQueryModel post) return new[] { post };
        if (result is IEnumerable rows) return rows.Cast<object>().SelectMany(EntityRows);
        return result?.GetType().GetProperty("Items")?.GetValue(result) as IEnumerable ?? Array.Empty<object>();
    }

    private static IEnumerable<object> EntityRows(object? row)
        => row is PostQueryModel ? [row]
            : row?.GetType().GetProperty("Items")?.GetValue(row) is IEnumerable grouped ? grouped.Cast<object>() : [];

    private static IQueryable GetComposableQuery(object? result)
        => result switch
        {
            IQueryable query => query,
            IDynamicQueryableObject query => query.GetQuery(),
            _ => throw new InvalidOperationException("Union operands must be composable queries."),
        };

    private async Task<IQueryable> LoadRootAsync(Type type, string expression, CancellationToken cancellationToken)
    {
        if (type == typeof(PostQueryModel))
            return (await _posts.ReadAsync(null, null, cancellationToken,
                includeMeta: expression.Contains(nameof(PostQueryModel.MetaValues), StringComparison.Ordinal))).AsQueryable();
        if (type == typeof(PostTypeDetail))
            return (await _postTypes.ListAllDetail(cancellationToken)).AsQueryable();
        if (type == typeof(PostCategoryDetail))
            return (await _categories.ListAllDetail(new() { Type = null, PostTypeName = null }, cancellationToken)).AsQueryable();
        if (type == typeof(PostCategoryTypeDetail))
            return (await _categoryTypes.ListAllDetail(new(), cancellationToken)).AsQueryable();
        if (type == typeof(FeedbackDetail))
            return (await _feedback.ListAllDetail(new(), cancellationToken)).AsQueryable();
        if (type == typeof(NavMenuDetail))
            return (await _menus.ListAllDetail(new(), cancellationToken)).AsQueryable();

        return await _metadata.ReadQueryModelAsync(type, cancellationToken) ?? GetEntityDbSet(type);
    }

    IQueryable GetEntityDbSet(Type entityType)
    {
        // DbContext.Set<TEntity>()
        var dbContext = _marsDbContext;
        MethodInfo methodSet = dbContext.GetType().GetMethod(nameof(DbContext.Set), BindingFlags.Public | BindingFlags.Instance, [])!;
        methodSet = methodSet.MakeGenericMethod(entityType);
        var query = (methodSet.Invoke(dbContext, null) as IQueryable)!;

        // QueryableExtensions.AsNoTracking<TEntity>(IQueryable<TEntity>)
        MethodInfo asNoTrackingMethod = typeof(EntityFrameworkQueryableExtensions)
            .GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m =>
                m.Name == nameof(EntityFrameworkQueryableExtensions.AsNoTracking) &&
                m.IsGenericMethodDefinition &&
                m.GetParameters().Length == 1);

        asNoTrackingMethod = asNoTrackingMethod.MakeGenericMethod(entityType);

        query = (IQueryable)asNoTrackingMethod.Invoke(null, [query])!;

        return query;
    }

    private async Task<IQueryable> LoadMetaTypeAsync(MetaModelSourceResult metaType, CancellationToken cancellationToken)
    {
        var rows = await _posts.ReadAsync(metaType.EntityUri[1], null, cancellationToken);
        return PostQueryProjection.Apply(rows, metaType.MetaEntityModelType);
    }

    async Task<IEnumerable<object>> ExecuteUnionExpressions(string linqExpression, XInterpreter ppt, CancellationToken cancellationToken)
    {
        var chains = TextHelper.ParseArguments(linqExpression);

        var items = new Dictionary<TypedIdKey, object>();

        foreach (var args in chains)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var efExpression = await Handle(args, ppt, autoCompleteWithList: false, cancellationToken);
            var internalQuery = GetComposableQuery(efExpression);

            var branch = internalQuery.Cast<object>().ToArray();
            var branchSource = _metaModelTypesLocator.ResolveEntityNameToSourceUri(args.Trim().Split('.', 2)[0]);
            if (branchSource is { IsMetaType: true } && _mtoRelationMaterializer is not null)
                await _mtoRelationMaterializer.FillAsync(branchSource.EntityUri[1], branch, cancellationToken);

            foreach (var item in branch)
            {
                var key = new TypedIdKey(item.GetType(), item switch
                {
                    IHasId row => row.Id,
                    _ => throw new InvalidOperationException($"Not found Id for type '{item.GetType()}'"),
                });
                if (!items.ContainsKey(key))
                    items.Add(key, item);
            }
        }

        return items.Values;
    }
}

internal record TypedIdKey(Type Type, Guid Id);
