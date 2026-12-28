using System.Text.Json.Nodes;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Entities;

namespace Mars.Data.Repositories.Mappings;

internal static class PostTypeMapping
{
    public static PostTypeSummary ToSummary(this PostTypeEntity entity)
        => new()
        {
            Id = entity.Id,
            Version = entity.Version,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            TypeName = entity.TypeName,
            Tags = entity.Tags,
            EnabledFeatures = entity.EnabledFeatures,
            Disabled = entity.Disabled,
            Visibility = (PostTypeVisibility)entity.Visibility,
            ImageFieldKey = entity.ImageFieldKey,
        };

    public static PostTypeDetail ToDetail(this PostTypeEntity entity)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            Title = entity.Title,
            TypeName = entity.TypeName,
            Tags = entity.Tags,
            ModifiedAt = entity.ModifiedAt,
            Version = entity.Version,
            EnabledFeatures = entity.EnabledFeatures,
            Disabled = entity.Disabled,
            Visibility = (PostTypeVisibility)entity.Visibility,
            ImageFieldKey = entity.ImageFieldKey,
            PostStatusList = entity.Statuses!.OrderBy(s => s.Order).ToDto(),
            MetaFields = entity.MetaFields!.ToDto(),

            Presentation = entity.Presentation.ToDto(),
            Form = entity.Options.GetFormLayout(),
            SystemFields = entity.Options.GetSystemFields(),
        };

    public static PostStatusDto ToDto(this PostStatusEntity entity)
        => new()
        {
            Id = entity.Id,
            Slug = entity.Slug,
            Title = entity.Title,
            Color = entity.Color,
            Order = entity.Order,
        };

    public static IReadOnlyCollection<PostTypeSummary> ToSummaryList(this IEnumerable<PostTypeEntity> entities)
        => entities.Select(ToSummary).ToArray();

    public static IReadOnlyCollection<PostTypeDetail> ToDetailList(this IEnumerable<PostTypeEntity> entities)
        => entities.Select(ToDetail).ToArray();

    public static IReadOnlyCollection<PostStatusDto> ToDto(this IEnumerable<PostStatusEntity> entities)
        => entities.Select(ToDto).ToArray();

    public static PostTypeEntity ToEntity(this CreatePostTypeQuery query)
        => new()
        {
            Id = query.Id ?? Guid.Empty,
            Title = query.Title,
            TypeName = query.TypeName,
            Tags = query.Tags.ToList(),

            Disabled = query.Disabled,
            Visibility = (EPostTypeVisibility)query.Visibility,
            ImageFieldKey = query.ImageFieldKey,
            EnabledFeatures = query.EnabledFeatures.ToList(),
            Statuses = query.PostStatusList.Select(s => ToEntity(s, null)).ToList(),
            MetaFields = query.MetaFields.ToEntity(),
            Options = ((JsonNode?)null).WithSystemFields(query.SystemFields),
        };

    public static PostStatusEntity ToEntity(this PostStatusDto query, DateTimeOffset? modifiedAt)
        => new()
        {
            Id = query.Id == Guid.Empty ? Guid.CreateVersion7() : query.Id,
            Title = query.Title,
            Slug = query.Slug,
            Color = query.Color,
            Order = query.Order,
            CreatedAt = DateTimeOffset.Now,
            ModifiedAt = modifiedAt,
        };

    public static PostTypeEntity ToEntity(this UpdatePostTypeQuery query)
        => new()
        {
            Id = query.Id,
            Title = query.Title,
            TypeName = query.TypeName,
            Tags = query.Tags.ToList(),
            EnabledFeatures = query.EnabledFeatures.ToList(),
            Disabled = query.Disabled,
            Visibility = (EPostTypeVisibility)query.Visibility,
            ImageFieldKey = query.ImageFieldKey,
            Statuses = query.PostStatusList.Select(status => status.ToEntity(null)).ToList(),
            MetaFields = query.MetaFields.ToEntity(),
            Options = ((JsonNode?)null).WithSystemFields(query.SystemFields),
        };

    public static PostTypePresentation ToDto(this PostTypePresentationEntity? entity)
        => entity is null
            ? PostTypePresentation.Default()
            : new()
            {
                ListViewTemplate = entity.ListViewTemplateSourceUri,
                Grid = PostTypeGridSettingsJson.Parse(entity.GridSettings),
            };

}
