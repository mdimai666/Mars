using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Models;

namespace Mars.Cms.Abstractions.Services;

public interface IMetaModelTypesLocator
{
    PostTypeDetail? GetPostTypeByName(string postTypeName);
    PostTypeDetail? GetPostTypeById(Guid id);
    bool ExistPostType(Guid id);
    bool ExistPostType(string postTypeName);
    IReadOnlyDictionary<string, PostTypeDetail> PostTypesDict();
    IReadOnlyCollection<string> ListMetaRelationModelProviderKeys();
    IMetaRelationModelProviderHandler? GetMetaRelationModelProvider(string modelName, IServiceProvider serviceProvider);
    IReadOnlyCollection<MetaRelationModel> AllMetaRelationsStructure(IServiceProvider serviceProvider);

    void InvalidatePostTypeCatalog();
    Task<MetaModelSourceResult?> ResolveEntitySource(string entityName, IPostTypeRepository postTypes, CancellationToken cancellationToken);
}

public record MetaModelSourceResult
{
    public required SourceUri EntityUri { get; init; }
    public required Type ModelType { get; init; }
    public PostTypeDetail? PostType { get; init; }
}
