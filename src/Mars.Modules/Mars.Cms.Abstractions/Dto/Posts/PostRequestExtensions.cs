using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.Posts;
using Mars.Server.Abstractions.Extensions;

namespace Mars.Cms.Abstractions.Dto.Posts;

public static class PostRequestExtensions
{
    public static CreatePostQuery ToQuery(this CreatePostRequest request, Guid userId, IDictionary<Guid, MetaFieldDto> metaFields)
        => new()
        {
            Id = request.Id,
            Title = request.Title,
            Type = request.Type,
            Slug = request.Slug,
            Tags = request.Tags,
            Content = request.Content,
            Status = request.Status,
            UserId = userId,
            MetaValues = request.MetaValues.ToQuery(metaFields),
            Excerpt = request.Excerpt,
            LangCode = request.LangCode,
            CategoryIds = request.CategoryIds,
        };

    public static UpdatePostQuery ToQuery(this UpdatePostRequest request, Guid userId, IDictionary<Guid, MetaFieldDto> metaFields)
        => new()
        {
            ExpectedVersion = request.ExpectedVersion,
            Id = request.Id,
            Title = request.Title,
            Type = request.Type,
            Slug = request.Slug,
            Tags = request.Tags,
            Content = request.Content,
            Status = request.Status,
            UserId = userId,
            MetaValues = request.MetaValues.ToQuery(metaFields).Select(WidenValue).ToArray(),
            Excerpt = request.Excerpt,
            LangCode = request.LangCode,
            CategoryIds = request.CategoryIds,
        };

    private static ModifyMetaValueDetailQuery WidenValue(ModifyMetaValueDetailQuery value)
        => value.MetaField.Type switch
        {
            MetaFieldType.Long when value.Long is null => value with { Long = value.Int },
            MetaFieldType.Decimal when value.Decimal is null => value with { Decimal = value.Long ?? value.Int },
            MetaFieldType.Text when value.StringText is null => value with { StringText = value.StringShort },
            _ => value,
        };

    public static ListPostQuery ToQuery(this ListPostQueryRequest request, string? postTypeName)
        => new()
        {
            Skip = request.Skip,
            Take = request.Take,
            Search = request.Search,
            Sort = request.Sort,

            Type = postTypeName,
            IncludeCategory = request.IncludeCategory,
            CategoryId = request.CategoryId,
            FilterIncludeDescendantsCategories = request.FilterIncludeDescendantsCategories,
            Ids = request.Ids,
            Filters = request.Filters,
            MetaFields = request.MetaFields,
        };

    public static ListPostQuery ToQuery(this TablePostQueryRequest request, string? postTypeName)
        => new()
        {
            Skip = request.ConvertPageAndPageSizeToSkip(),
            Take = request.PageSize,
            Search = request.Search,
            Sort = request.Sort,

            Type = postTypeName,
            IncludeCategory = request.IncludeCategory,
            CategoryId = request.CategoryId,
            FilterIncludeDescendantsCategories = request.FilterIncludeDescendantsCategories,
            Filters = request.Filters,
            MetaFields = request.MetaFields,
        };

}
