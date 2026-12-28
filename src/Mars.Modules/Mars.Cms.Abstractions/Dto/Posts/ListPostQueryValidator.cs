using FluentValidation;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Core.Constants;
using Mars.Core.Extensions;

namespace Mars.Cms.Abstractions.Dto.Posts;

public class ListPostQueryValidator : AbstractValidator<ListPostQuery>
{
    static readonly HashSet<string> AllowedSortColumns = new(comparer: StringComparer.OrdinalIgnoreCase) {
        nameof(PostListItemResponse.Id),
        nameof(PostListItemResponse.CreatedAt),
        nameof(PostListItemResponse.Slug),
        nameof(PostListItemResponse.Title),
        nameof(PostListItemResponse.Status),
        nameof(PostListItemResponse.Author),
        nameof(PostListItemResponse.Categories),
        nameof(PostListItemResponse.Tags),
        };

    public ListPostQueryValidator(IMetaModelTypesLocator metaModelTypesLocator)
    {
        RuleFor(x => x.Type)
            .Must(v => v == null || metaModelTypesLocator.GetPostTypeByName(v) != null)
            .WithErrorCode(nameof(HttpConstants.UserActionErrorCode466))
            .WithMessage(v => $"post type '{v.Type}' not exist");

        RuleFor(x => x.Sort)
            .Must((query, sort) =>
            {
                var column = sort!.TrimStart('-');
                if (AllowedSortColumns.Contains(column)) return true;
                if (query.Type is null || !column.StartsWith(PostTypeGridConstants.MetaSortPrefix, StringComparison.Ordinal))
                    return false;

                var key = column[PostTypeGridConstants.MetaSortPrefix.Length..];
                return metaModelTypesLocator.GetPostTypeByName(query.Type)?.MetaFields.Any(field =>
                    field.Key == key && field is { Type: MetaFieldType.Decimal, IsNullable: true, IsMultiple: false }) == true;
            })
            .When(x => x.Sort.IsNotNullOrEmpty())
            .WithMessage(x => $"Sorting by field '{x.Sort}' not support");
    }
}
