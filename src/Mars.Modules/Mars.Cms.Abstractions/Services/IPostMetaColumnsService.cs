using Mars.Cms.Abstractions.Dto.Posts;

namespace Mars.Cms.Abstractions.Services;

public interface IPostMetaColumnsService
{
    Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string?>>> FormatAsync(
        IReadOnlyCollection<PostSummary> posts, CancellationToken cancellationToken);
}
