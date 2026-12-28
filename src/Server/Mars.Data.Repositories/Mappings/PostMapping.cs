using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Entities;
using Mars.Data.Repositories.Helpers;
using PostRow = Mars.Data.Repositories.Helpers.PostReads.ReadRow;

namespace Mars.Data.Repositories.Mappings;

internal static class PostMapping
{
    public static PostSummary ToSummary(this PostRow entity)
        => new()
        {
            Id = entity.Id,
            Version = entity.Version,
            CreatedAt = entity.CreatedAt,
            ModifiedAt = entity.ModifiedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Tags = entity.Tags,
            Slug = entity.Slug,
            Author = ToPostAuthor(entity.User.Id, entity.User.UserName, entity.User.FirstName, entity.User.LastName),
            Status = GetStatus(entity),
            Categories = entity.Categories,
        };

    public static PostDetail ToDetail(this PostRow entity)
        => new()
        {
            Id = entity.Id,
            Version = entity.Version,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Slug = entity.Slug,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Content = entity.Content,
            Excerpt = entity.Excerpt,
            LangCode = entity.LangCode,
            Author = ToPostAuthor(entity.User.Id, entity.User.UserName, entity.User.FirstName, entity.User.LastName),
            MetaValues = CmsMetaJson.ToDictionary(entity.MetaValues, preserveVariantOrder: true),
            Status = GetStatus(entity),
            Categories = entity.Categories ?? [],
        };

    public static PostEditDetail ToEditDetail(this PostRow entity)
        => new()
        {
            Id = entity.Id,
            Version = entity.Version,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Slug = entity.Slug,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Content = entity.Content,
            Author = ToPostAuthor(entity.User.Id, entity.User.UserName, entity.User.FirstName, entity.User.LastName),
            Status = entity.PostStatus?.Slug ?? "",
            Excerpt = entity.Excerpt,
            LangCode = entity.LangCode,
            CategoryIds = entity.Categories!.Select(s => s.Id).ToList(),
            MetaValues = entity.MetaValues.Select(value => value.ToDetail()).ToArray(),
        };

    public static KeyValuePair<string, string>? GetStatus(PostRow entity)
        => GetStatus(entity.PostType!.EnabledFeatures, entity.PostStatus?.Slug, entity.PostStatus?.Title);

    private static KeyValuePair<string, string>? GetStatus(List<string> features, string? slug, string? title)
        => slug != null && features.Contains(PostTypeConstants.Features.Status) ? new(slug, title!) : null;

    public static IReadOnlyCollection<PostDetail> ToDetailList(this IEnumerable<PostRow> entities)
        => entities.Select(ToDetail).ToArray();

    public static PostAuthor ToPostAuthor(this UserEntity entity)
        => ToPostAuthor(entity.Id, entity.UserName, entity.FirstName, entity.LastName);

    private static PostAuthor ToPostAuthor(Guid id, string? userName, string? firstName, string? lastName)
        => new()
        {
            Id = id,
            UserName = userName,
            DisplayName = string.Join(' ', lastName, firstName),
        };

    public static PostDetailWithType ToDetailWithType(this PostRow entity, PostTypeDetail type)
        => new()
        {
            Id = entity.Id,
            Version = entity.Version,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Slug = entity.Slug,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Content = entity.Content,
            Excerpt = entity.Excerpt,
            LangCode = entity.LangCode,
            Author = ToPostAuthor(entity.User.Id, entity.User.UserName, entity.User.FirstName, entity.User.LastName),
            MetaValues = CmsMetaJson.ToDictionary(entity.MetaValues, preserveVariantOrder: true),
            Status = GetStatus(entity),
            PostType = type,
            Categories = entity.Categories ?? [],
        };
}
