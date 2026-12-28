using Mars.Cms.Abstractions.Dto.PostTypes;

namespace Mars.Cms.Abstractions.Services;

public interface IMetaEntityTypeProvider
{
    Task<IReadOnlyCollection<MtoModelInfo>> GenerateMetaTypes();
    Task<IReadOnlyCollection<MtoModelInfo>> GenerateMetaTypes(IReadOnlyCollection<PostTypeDetail> postTypes);
    Task<string> GenerateMetaTypesSourceCode();
}

public record MtoModelInfo
{
    public required Type CreatedType { get; init; }
    public required Type BaseEntityType { get; init; }
    public required string KeyName { get; set; }
}
