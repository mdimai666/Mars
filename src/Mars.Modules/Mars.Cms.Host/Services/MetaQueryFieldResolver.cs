using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Contexts;
using Mars.Data.Repositories.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Services;

internal class MetaQueryFieldResolver : IMetaQueryFieldResolver
{
    private readonly MarsDbContext _marsDbContext;
    private readonly IPostTypeRepository _postTypes;
    private readonly IMetaFieldMaterializerService _metaFieldMaterializer;

    public MetaQueryFieldResolver(
        MarsDbContext marsDbContext,
        IPostTypeRepository postTypes,
        IMetaFieldMaterializerService metaFieldMaterializer)
    {
        _marsDbContext = marsDbContext;
        _postTypes = postTypes;
        _metaFieldMaterializer = metaFieldMaterializer;
    }

    public async Task<Dictionary<string, Dictionary<Guid, object?>>> ResolveAsync(
        PostTypeDetail postType,
        IReadOnlyCollection<Guid> postIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, Dictionary<Guid, object?>>();

        var queryFields = postType.MetaFields.Where(f => f.Type == MetaFieldType.Query).ToList();
        if (queryFields.Count == 0 || postIds.Count == 0) return result;

        foreach (var field in queryFields)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var def = field.GetQueryDefinition();
            if (def is null) continue;

            // пока поддержан только пресет обратной связи на цели Post.<typeName>
            var parts = def.Target.Split('.', 2);
            if (parts[0] != "Post" || parts.Length < 2) continue;

            var targetType = await _postTypes.GetDetailByName(parts[1], cancellationToken);
            if (targetType is null) continue;

            var backField = targetType.MetaFields.FirstOrDefault(field => field.Key == def.BackReferenceKey
                                                                      && field.Type == MetaFieldType.Relation);
            if (backField is null) continue;

            // целевые посты, чьё Relation-поле ссылается на текущие посты
            var isPostgreSql = _marsDbContext.Database.IsNpgsql();
            var linksQuery = isPostgreSql && PostReferenceStorage.IsMapped(backField.Type, backField.ModelName)
                ? PostReferenceStorage.Query(_marsDbContext, targetType.Id, [backField.Id])
                    .Where(value => postIds.Contains(value.TargetId))
                    .Select(value => new { FromPostId = value.PostId, ToPostId = value.TargetId })
                : (isPostgreSql ? PostMetaValueReader.QueryField(_marsDbContext, backField.Id) : _marsDbContext.PostMetaValues.AsNoTracking())
                    .Where(value => value.MetaFieldId == backField.Id && value.ModelId != null && postIds.Contains(value.ModelId.Value))
                    .Select(value => new { FromPostId = value.PostId, ToPostId = value.ModelId!.Value });
            var links = await linksQuery.ToListAsync(cancellationToken);

            if (links.Count == 0)
            {
                result[field.Key] = postIds.ToDictionary(id => id, _ => (object?)Array.Empty<object?>());
                continue;
            }

            var targetIds = links.Select(l => l.FromPostId).Distinct().ToList();
            var models = await _metaFieldMaterializer.GetModelByIds(
                new MetaFieldMaterializerQuery { Ids = targetIds, Type = MetaFieldType.Relation, ModelName = def.Target },
                cancellationToken);

            result[field.Key] = postIds.ToDictionary(
                id => id,
                id => (object?)links.Where(l => l.ToPostId == id)
                                    .Select(l => models.GetValueOrDefault(l.FromPostId)?.ModelDto)
                                    .ToArray());
        }

        return result;
    }
}
