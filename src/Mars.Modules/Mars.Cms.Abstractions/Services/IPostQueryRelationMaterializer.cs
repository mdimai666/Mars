using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;

namespace Mars.Cms.Abstractions.Services;

public interface IPostQueryRelationMaterializer
{
    Task FillAsync(PostTypeDetail postType, IReadOnlyList<PostQueryRow> page, CancellationToken cancellationToken);
}
