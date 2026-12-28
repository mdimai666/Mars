using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Core.Utils;
using Mars.Data.Entities;

namespace Mars.Data.Repositories.Mappings;

internal static class PostMapping
{
    public static IQueryable<PostSummary> SelectSummary(this IQueryable<PostEntity> posts, bool includeCategories)
        => posts.Select(p => new PostSummary
        {
            Id = p.Id,
            CreatedAt = p.CreatedAt,
            ModifiedAt = p.ModifiedAt,
            Title = p.Title,
            Type = p.PostType!.TypeName,
            Tags = p.Tags,
            Slug = p.Slug,
            Author = new PostAuthor
            {
                Id = p.User!.Id,
                UserName = p.User.UserName,
                DisplayName = p.User.LastName + " " + p.User.FirstName,
            },
            Status = p.PostStatus == null ? null : GetStatus(p.PostType.EnabledFeatures, p.PostStatus.Slug, p.PostStatus.Title),
            Categories = includeCategories ? p.Categories!.Select(c => c.ToSummary()).ToList() : null,
        });

    public static PostSummary ToSummary(this PostEntity entity)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            ModifiedAt = entity.ModifiedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Tags = entity.Tags,
            Slug = entity.Slug,
            Author = entity.User!.ToPostAuthor(),
            Status = GetStatus(entity),
            Categories = entity.Categories?.ToSummaryList(),
        };

    public static PostDetail ToDetail(this PostEntity entity)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Slug = entity.Slug,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Content = entity.Content,
            Excerpt = entity.Excerpt,
            LangCode = entity.LangCode,
            Author = entity.User!.ToPostAuthor(),
            MetaValues = entity.MetaValues!.ToDictionaryDto(),
            Status = GetStatus(entity),
            Categories = entity.Categories!.ToSummaryList(),
        };

    public static PostEditDetail ToEditDetail(this PostEntity entity)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Slug = entity.Slug,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Content = entity.Content,
            Author = entity.User!.ToPostAuthor(),
            Status = entity.PostStatus?.Slug ?? "",
            Excerpt = entity.Excerpt,
            LangCode = entity.LangCode,
            CategoryIds = entity.Categories!.Select(s => s.Id).ToList(),
            MetaValues = entity.MetaValues!.ToDetailDto(),
        };

    public static KeyValuePair<string, string>? GetStatus(PostEntity entity)
        => GetStatus(entity.PostType!.EnabledFeatures, entity.PostStatus?.Slug, entity.PostStatus?.Title);

    private static KeyValuePair<string, string>? GetStatus(List<string> features, string? slug, string? title)
        => slug != null && features.Contains(PostTypeConstants.Features.Status) ? new(slug, title!) : null;

    public static IReadOnlyCollection<PostSummary> ToSummaryList(this IEnumerable<PostEntity> entities)
        => entities.Select(ToSummary).ToArray();

    public static IReadOnlyCollection<PostDetail> ToDetailList(this IEnumerable<PostEntity> entities)
        => entities.Select(ToDetail).ToArray();

    public static PostAuthor ToPostAuthor(this UserEntity entity)
        => new()
        {
            Id = entity.Id,
            UserName = entity.UserName,
            DisplayName = string.Join(' ', entity.LastName, entity.FirstName),
        };

    public static PostEntity ToEntity(this CreatePostQuery query, PostTypeEntity postType)
    {
        var postEntity = new PostEntity()
        {
            Id = query.Id ?? Guid.Empty,
            Slug = query.Slug,
            Title = query.Title,
            PostTypeId = postType.Id,
            Tags = query.Tags.ToList(),
            StatusId = ResolveStatusId(postType, query.Status),
            UserId = query.UserId,
            Content = query.Content,

            Excerpt = query.Excerpt,
            LangCode = query.LangCode,
            MetaValues = query.MetaValues.ToEntity<PostMetaValueEntity>(),
        };
        postEntity.PostPostCategories = query.CategoryIds.Select(categoryId =>
            new PostPostCategoriesEntity
            {
                Post = postEntity,
                PostCategoryId = categoryId
            }).ToList();

        return postEntity;
    }

    /// <summary>
    /// Резолвит строку-слаг статуса в ИД статуса типа; пусто/нет такого — null
    /// </summary>
    public static Guid? ResolveStatusId(PostTypeEntity postType, string? statusSlug)
    {
        if (string.IsNullOrEmpty(statusSlug)) return null;
        return postType.Statuses?.FirstOrDefault(s => s.Slug == statusSlug)?.Id;
    }

    public static PostEntity UpdateEntity(this PostEntity entity, UpdatePostQuery query)
    {
        entity.Title = query.Title;
        entity.Slug = query.Slug;
        entity.Tags = query.Tags.ToList();
        entity.Content = query.Content;
        entity.Excerpt = query.Excerpt;
        entity.LangCode = query.LangCode;

        var existIds = entity.PostPostCategories!.Select(s => s.PostCategoryId).ToList();
        var categoryDiff = DiffList.FindDifferences(existIds, query.CategoryIds);
        if (categoryDiff.HasChanges)
        {
            foreach (var id in categoryDiff.ToRemove)
            {
                var item = entity.PostPostCategories!.First(s => s.PostCategoryId == id);
                entity.PostPostCategories.Remove(item);
            }
            foreach (var id in categoryDiff.ToAdd)
            {
                entity.PostPostCategories.Add(new()
                {
                    PostId = entity.Id,
                    PostCategoryId = id,
                });
            }
        }

        entity.ModifiedAt = DateTimeOffset.Now;
        return entity;
    }

    public static PostDetailWithType ToDetailWithType(this PostEntity entity)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            Type = entity.PostType!.TypeName,
            Slug = entity.Slug,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Content = entity.Content,
            Excerpt = entity.Excerpt,
            LangCode = entity.LangCode,
            Author = entity.User!.ToPostAuthor(),
            MetaValues = entity.MetaValues!.ToDictionaryDto(),
            Status = GetStatus(entity),
            PostType = entity.PostType.ToDetail(),
            Categories = entity.Categories!.ToSummaryList(),
        };
}
