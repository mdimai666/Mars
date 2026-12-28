using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Core.Interfaces;

namespace Mars.Cms.Abstractions.Dto.Posts;

public class PostQueryModel : IHasId, IEquatable<PostQueryModel>
{
    public Guid Id { get; set; }
    public long Version { get; init; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ModifiedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public List<string> Tags { get; set; } = [];
    public string? Content { get; set; }
    public string? Excerpt { get; set; }
    public string LangCode { get; set; } = "";
    public Guid UserId { get; set; }
    public PostQueryAuthor? User { get; set; }
    public Guid PostTypeId { get; set; }
    public PostQueryType? PostType { get; set; }
    public Guid? StatusId { get; set; }
    public PostQueryStatus? PostStatus { get; set; }
    public MetaValueDetailDto[] MetaValues { get; set; } = [];
    public List<PostCategorySummary> Categories { get; set; } = [];

    public bool Equals(PostQueryModel? other) => other is not null && GetType() == other.GetType() && Id == other.Id;

    public override bool Equals(object? obj) => obj is PostQueryModel other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(GetType(), Id);
}

public sealed record PostQueryAuthor(Guid Id, string? UserName, string? FirstName, string? LastName)
{
    public string FullName => string.Join(' ', new[] { LastName, FirstName }.OfType<string>());
}

public sealed record PostQueryType : PostTypeSummary
{
    public DateTimeOffset? ModifiedAt { get; init; }
}

public sealed record PostQueryStatus(Guid Id, string Slug, string Title, string Color, int Order)
{
    public Guid PostTypeId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
}
