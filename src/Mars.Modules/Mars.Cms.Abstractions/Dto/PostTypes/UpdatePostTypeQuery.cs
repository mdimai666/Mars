using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Forms.Contracts;

namespace Mars.Cms.Abstractions.Dto.PostTypes;

/// <summary>
/// <see cref="UpdatePostTypeRequest"/>
/// </summary>
public record UpdatePostTypeQuery : IGeneralPostTypeQuery, IGeneralMetaFieldsSupportDto
{
    public required Guid Id { get; init; }
    public uint? ExpectedVersion { get; init; }
    public required string Title { get; init; }
    public required string TypeName { get; init; }
    public required IReadOnlyCollection<string> Tags { get; init; }

    public required IReadOnlyCollection<PostStatusDto> PostStatusList { get; init; }
    public required IReadOnlyCollection<string> EnabledFeatures { get; init; }
    public required bool Disabled { get; init; }
    public required PostTypeVisibility Visibility { get; init; }

    public required IReadOnlyCollection<MetaFieldDto> MetaFields { get; init; }
    public string? ImageFieldKey { get; init; }

    /// <summary>Параметры системных полей; null — не прислали, сохранённые в Options не трогаем</summary>
    public IReadOnlyCollection<FormFieldSettings>? SystemFields { get; init; }
}
