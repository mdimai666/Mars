using System.Collections;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Services;

internal class MtoRelationMaterializer : IMtoRelationMaterializer
{
    private readonly MarsDbContext _marsDbContext;
    private readonly IPostQueryRepository _posts;
    private readonly IFeedbackRepository _feedback;
    private readonly INavMenuRepository _menus;

    public MtoRelationMaterializer(MarsDbContext marsDbContext,
        IPostQueryRepository posts, IFeedbackRepository feedback, INavMenuRepository menus)
    {
        _marsDbContext = marsDbContext;
        _posts = posts;
        _feedback = feedback;
        _menus = menus;
    }

    public async Task FillAsync(PostTypeDetail postType, IEnumerable items, CancellationToken cancellationToken)
    {
        var list = items.Cast<object>().Where(s => s is not null).ToList();
        if (list.Count == 0) return;

        var relationFields = postType.MetaFields
            .Where(f => f.Type == MetaFieldType.Relation && !string.IsNullOrEmpty(f.ModelName))
            .ToList();
        if (relationFields.Count == 0) return;

        var itemType = list[0].GetType();

        foreach (var field in relationFields)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var idProp = itemType.GetProperty($"{field.Key}Id");
            var navProp = itemType.GetProperty(field.Key);
            if (idProp is null || navProp is null || !navProp.CanWrite) continue;

            var ids = list.Select(s => idProp.GetValue(s) as Guid?)
                          .Where(g => g.HasValue)
                          .Select(g => g!.Value)
                          .Distinct()
                          .ToList();
            if (ids.Count == 0) continue;

            var targets = await LoadTargetsAsync(field.ModelName!, navProp.PropertyType, ids, cancellationToken);
            if (targets.Count == 0) continue;

            foreach (var item in list)
            {
                if (idProp.GetValue(item) is Guid id
                    && targets.TryGetValue(id, out var target)
                    && navProp.PropertyType.IsInstanceOfType(target))
                {
                    navProp.SetValue(item, target);
                }
            }
        }
    }

    async Task<Dictionary<Guid, object>> LoadTargetsAsync(string modelName, Type targetType, List<Guid> ids, CancellationToken cancellationToken)
    {
        var parts = modelName.Split('.', 2);
        var root = parts[0];
        string? subType = parts.Length > 1 ? parts[1] : null;

        switch (root)
        {
            case "Post" when subType is null:
                return (await _posts.ReadAsync(null, ids.ToArray(), cancellationToken, includeMeta: false))
                    .ToDictionary(row => row.Id, row => (object)row);

            case "Post":
                var rows = await _posts.ReadAsync(subType!, ids.ToArray(), cancellationToken);
                IEnumerable<PostQueryModel> targets = targetType == typeof(PostQueryModel)
                    ? rows
                    : PostQueryProjection.Apply(rows, targetType).Cast<PostQueryModel>();
                return targets.ToDictionary(row => row.Id, row => (object)row);

            case "User":
                return (await _marsDbContext.Users.AsNoTracking()
                                            .Where(s => ids.Contains(s.Id))
                                            .ToListAsync(cancellationToken))
                        .ToDictionary(s => s.Id, s => (object)s);

            case "File":
                return (await _marsDbContext.Files.AsNoTracking()
                                            .Where(s => ids.Contains(s.Id))
                                            .ToListAsync(cancellationToken))
                        .ToDictionary(s => s.Id, s => (object)s);

            case "Feedback":
                return (await _feedback.ListAllDetail(new() { Ids = ids }, cancellationToken))
                    .ToDictionary(row => row.Id, row => (object)row);

            case "NavMenu":
                return (await _menus.ListAllDetail(new() { Ids = ids }, cancellationToken))
                    .ToDictionary(row => row.Id, row => (object)row);

            default:
                return [];
        }
    }
}
