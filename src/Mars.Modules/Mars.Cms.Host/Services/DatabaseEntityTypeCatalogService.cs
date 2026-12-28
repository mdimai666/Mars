using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.PostCategoryTypes;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Services;
using Mars.Contracts.Models;
using Mars.Core.Extensions;
using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Services;

public class DatabaseEntityTypeCatalogService : IDatabaseEntityTypeCatalogService
{
    private sealed record Source(string Name, string Plural, Type Model);

    private static readonly Source[] _cms =
    [
        new("Post", "Posts", typeof(PostQueryModel)),
        new("PostType", "PostTypes", typeof(PostTypeDetail)),
        new("PostCategory", "PostCategories", typeof(PostCategoryDetail)),
        new("PostCategoryType", "PostCategoryTypes", typeof(PostCategoryTypeDetail)),
        new("NavMenu", "NavMenus", typeof(NavMenuDetail)),
        new("Feedback", "Feedbacks", typeof(FeedbackDetail)),
        new("PostStatus", "PostStatuses", typeof(PostStatusQueryModel)),
        new("PostTypePresentation", "PostTypePresentations", typeof(PostTypePresentationQueryModel)),
        new("MetaField", "MetaFields", typeof(PostFieldQueryModel)),
        new("NonPostMetaField", "NonPostMetaFields", typeof(NonPostFieldQueryModel)),
        new("PostMetaValue", "PostMetaValues", typeof(PostValueQueryModel)),
        new("PostCategoryMetaValue", "PostCategoryMetaValues", typeof(PostCategoryValueQueryModel)),
        new("MetaSequence", "MetaSequences", typeof(MetaSequenceQueryModel)),
    ];

    private static readonly IReadOnlyDictionary<SourceUri, EntitySourceResult> _byUri;
    private static readonly IReadOnlyDictionary<string, EntitySourceResult> _byName;

    static DatabaseEntityTypeCatalogService()
    {
        var cmsNames = _cms.Select(source => source.Plural).ToHashSet();
        var core = typeof(MarsDbContext).GetProperties()
            .Where(property => property.PropertyType.IsGenericType
                && property.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>)
                && !cmsNames.Contains(property.Name))
            .Select(property =>
            {
                var model = property.PropertyType.GenericTypeArguments[0];
                return new Source(model.Name.TrimSubstringEnd("Entity"), property.Name, model);
            });

        var byUri = new Dictionary<SourceUri, EntitySourceResult>();
        var byName = new Dictionary<string, EntitySourceResult>(StringComparer.Ordinal);
        foreach (var source in _cms.Concat(core))
        {
            var result = new EntitySourceResult { EntityUri = "/" + source.Name, IsMetaType = false, MetaEntityModelType = source.Model };
            byUri.Add(result.EntityUri, result);
            byName[source.Name] = result;
            byName[source.Plural] = result;
            byName[source.Name + "Entity"] = result;
        }
        _byUri = byUri;
        _byName = byName;
    }

    public EntitySourceResult? ResolveName(string entityName) => _byName.GetValueOrDefault(entityName);

    public IReadOnlyCollection<EntitySourceResult> ListEntities() => _byUri.Values.ToArray();

    public EntitySourceResult? Entity(SourceUri sourceUri) => _byUri.GetValueOrDefault(sourceUri);
}
