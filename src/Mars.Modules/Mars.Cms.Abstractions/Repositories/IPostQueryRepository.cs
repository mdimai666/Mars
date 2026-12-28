using Mars.Cms.Abstractions.Dto.Posts;

namespace Mars.Cms.Abstractions.Repositories;

public interface IPostQueryRepository
{
    Task<IReadOnlyCollection<PostQueryModel>> ReadAsync(string? type, Guid[]? ids, CancellationToken cancellationToken,
        bool includeMeta = true);
}
