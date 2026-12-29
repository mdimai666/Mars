using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Services;

internal class PostQueryRelationMaterializer : IPostQueryRelationMaterializer
{
    private readonly MarsDbContext _marsDbContext;
    private readonly IPostQueryRepository _posts;
    private readonly IPostTypeRepository _postTypes;
    private readonly IFeedbackRepository _feedback;
    private readonly INavMenuRepository _menus;

    public PostQueryRelationMaterializer(MarsDbContext marsDbContext,
        IPostQueryRepository posts, IPostTypeRepository postTypes, IFeedbackRepository feedback, INavMenuRepository menus)
    {
        _marsDbContext = marsDbContext;
        _posts = posts;
        _postTypes = postTypes;
        _feedback = feedback;
        _menus = menus;
    }

    public async Task FillAsync(PostTypeDetail postType, IReadOnlyList<PostQueryRow> page, CancellationToken cancellationToken)
    {
        if (page.Count == 0) return;

        var relationFields = postType.MetaFields
            .Where(field => field.Type == MetaFieldType.Relation && !string.IsNullOrEmpty(field.ModelName));
        foreach (var fields in relationFields.GroupBy(field => field.ModelName!))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var links = (from field in fields
                         from row in page
                         let id = row.Post.MetaValues.FirstOrDefault(value => value.MetaField.Id == field.Id)?.ModelId
                         where id.HasValue
                         select (Row: row, field.Key, Id: id.GetValueOrDefault())).ToArray();
            if (links.Length == 0) continue;

            var targets = await LoadTargetsAsync(fields.Key, links.Select(link => link.Id).Distinct().ToArray(), cancellationToken);
            foreach (var (row, key, id) in links)
            {
                if (targets.TryGetValue(id, out var target))
                    row.SetRelation(key, target);
            }
        }
    }

    private async Task<Dictionary<Guid, object>> LoadTargetsAsync(string modelName, Guid[] ids, CancellationToken cancellationToken)
    {
        var parts = modelName.Split('.', 2);
        var root = parts[0];
        string? subType = parts.Length > 1 ? parts[1] : null;

        switch (root)
        {
            case "Post" when subType is null:
                return (await _posts.ReadAsync(null, ids, cancellationToken, includeMeta: false))
                    .ToDictionary(row => row.Id, row => (object)row);

            case "Post":
                var targetType = await _postTypes.GetDetailByName(subType!, cancellationToken);
                if (targetType is null) return [];
                var rows = await _posts.ReadAsync(subType!, ids, cancellationToken);
                return rows.ToDictionary(row => row.Id, row => (object)new PostQueryRow(row, targetType));

            case "User":
                return (await _marsDbContext.Users.AsNoTracking()
                                            .Where(s => ids.Contains(s.Id))
                                            .Select(s => new PostQueryAuthor(s.Id, s.UserName, s.FirstName, s.LastName))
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
