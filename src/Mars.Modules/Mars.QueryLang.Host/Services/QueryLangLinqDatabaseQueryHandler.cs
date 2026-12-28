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
    private readonly IMtoRelationMaterializer _mtoRelationMaterializer;
    private readonly CmsQueryRepository _cms;
    private readonly IPostTypeRepository _postTypes;
    private readonly IMetaEntityTypeProvider _metaEntityTypeProvider;
    private readonly IPostCategoryRepository _categories;
    private readonly IPostCategoryTypeRepository _categoryTypes;
    private readonly IFeedbackRepository _feedback;
    private readonly INavMenuRepository _menus;

    public QueryLangLinqDatabaseQueryHandler(MarsDbContext MarsDbContext,
                                            IMetaModelTypesLocator metaModelTypesLocator,
                                            CmsQueryRepository cms,
                                            IPostTypeRepository postTypes,
                                            IMetaEntityTypeProvider metaEntityTypeProvider,
                                            IPostCategoryRepository categories,
                                            IPostCategoryTypeRepository categoryTypes,
                                            IFeedbackRepository feedback,
                                            INavMenuRepository menus,
                                            IMtoRelationMaterializer mtoRelationMaterializer)
    {
        _marsDbContext = MarsDbContext;
        _metaModelTypesLocator = metaModelTypesLocator;
        _mtoRelationMaterializer = mtoRelationMaterializer;
        _cms = cms;
        _postTypes = postTypes;
        _metaEntityTypeProvider = metaEntityTypeProvider;
        _categories = categories;
        _categoryTypes = categoryTypes;
        _feedback = feedback;
        _menus = menus;
    }

    public Task<object?> Handle(string linqExpression, XInterpreter ppt, CancellationToken cancellationToken)
    {
        return Handle(linqExpression, ppt, true, cancellationToken);
    }

    private async Task<object?> Handle(string linqExpression, XInterpreter ppt, bool autoCompleteWithList, CancellationToken cancellationToken)
    {
        linqExpression = linqExpression.Trim();
        if (linqExpression.StartsWith("Union(")) return await ExecuteUnionExpressions(linqExpression, ppt, cancellationToken);

        var sourceName = linqExpression.Split('.', 2)[0].Trim();
        var resolveResult = _metaModelTypesLocator.ResolveEntityNameToSourceUri(sourceName);
        PostTypeDetail? postType = null;
        if (resolveResult is null)
        {
            var visibleTypes = await _postTypes.ListAllDetail(cancellationToken);
            postType = visibleTypes.SingleOrDefault(type => type.TypeName == sourceName)
                ?? throw new InvalidOperationException($"QueryLang source '{sourceName}' was not found.");
            var model = (await _metaEntityTypeProvider.GenerateMetaTypes(visibleTypes)).Single(type => type.KeyName == sourceName);
            resolveResult = new MetaModelSourceResult
            {
                EntityUri = $"/Post/{sourceName}",
                IsMetaType = true,
                BaseEntityType = model.BaseEntityType,
                MetaEntityModelType = model.CreatedType,
            };
        }
        else if (resolveResult.IsMetaType)
        {
            postType = _metaModelTypesLocator.GetPostTypeByName(sourceName)
                ?? throw new InvalidOperationException($"QueryLang source '{sourceName}' was not found.");
        }

        if (resolveResult.IsMetaType || CmsQueryRepository.Supports(resolveResult.MetaEntityModelType))
        {
            if (!autoCompleteWithList)
                throw new NotSupportedException("CMS QueryLang does not support Union.");
            return await ExecuteCmsQuery(linqExpression, sourceName, resolveResult, postType, ppt, cancellationToken);
        }

        var chains = TextHelper.ParseChainPairKeyValue(linqExpression);
        var query = GetEntityDbSet(resolveResult.MetaEntityModelType);
        IDynamicQueryableObject instance = new EfStringQuery(query, ppt);
        object? result = instance;

        foreach (var (methodName, args) in chains)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (methodName == nameof(Queryable.Union))
            {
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

        return result;
    }

    private async Task<object?> ExecuteCmsQuery(string expression, string sourceName, MetaModelSourceResult source,
        PostTypeDetail? postType, XInterpreter interpreter, CancellationToken cancellationToken)
    {
        var request = CmsQuerySyntax.Parse(expression, sourceName, interpreter);
        var type = source.IsMetaType ? typeof(PostQueryModel) : source.MetaEntityModelType;
        var result = await _cms.ExecuteAsync(type, postType, request, cancellationToken);
        if (result is not IEnumerable rows)
            return result;

        if (result is Guid[] ids && ids.Length > 0)
        {
            // Detail operations are scoped to the IDs selected by PostgreSQL.
            if (type == typeof(PostCategoryDetail))
                rows = InPageOrder(ids, await _categories.ListAllDetail(new() { Ids = ids, Type = null, PostTypeName = null }, cancellationToken), row => row.Id);
            else if (type == typeof(PostCategoryTypeDetail))
                rows = InPageOrder(ids, await _categoryTypes.ListAllDetail(new() { Ids = ids }, cancellationToken), row => row.Id);
            else if (type == typeof(FeedbackDetail))
                rows = InPageOrder(ids, await _feedback.ListAllDetail(new() { Ids = ids }, cancellationToken), row => row.Id);
            else if (type == typeof(NavMenuDetail))
                rows = InPageOrder(ids, await _menus.ListAllDetail(new() { Ids = ids }, cancellationToken), row => row.Id);
        }
        if (rows is Guid[])
            rows = Array.CreateInstance(type, 0);

        var projected = postType is not null
            ? PostQueryProjection.Apply((IEnumerable<PostQueryModel>)rows, source.MetaEntityModelType)
            : rows.AsQueryable();
        var page = (IEnumerable)new EfStringQuery(projected, interpreter).ToList("");
        if (postType is not null)
            await _mtoRelationMaterializer.FillAsync(postType, page, cancellationToken);

        return request.Result == CmsQueryRepository.Result.First ? page.Cast<object>().FirstOrDefault() : page;
    }

    private static T[] InPageOrder<T>(Guid[] ids, IReadOnlyCollection<T> rows, Func<T, Guid> id)
    {
        var positions = ids.Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index);
        return rows.OrderBy(row => positions[id(row)]).ToArray();
    }

    private static IQueryable GetComposableQuery(object? result)
        => result switch
        {
            IQueryable query => query,
            IDynamicQueryableObject query => query.GetQuery(),
            _ => throw new InvalidOperationException("Union operands must be composable queries."),
        };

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
