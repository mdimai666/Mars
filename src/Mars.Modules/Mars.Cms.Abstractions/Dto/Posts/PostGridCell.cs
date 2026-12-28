using Mars.Cms.Abstractions.Dto.MetaFields;

namespace Mars.Cms.Abstractions.Dto.Posts;

public sealed record PostGridCell(
    MetaFieldDto Field,
    IReadOnlyList<MetaValueDetailDto> Values,
    string? PostTitles);
