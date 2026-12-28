using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Utils;
using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Extensions;
using Mars.Data.Entities;
using DefaultValueContract = Mars.Cms.Contracts.MetaFields.MetaFieldDefaultValue;
using DefaultValueOwned = Mars.Data.OwnedTypes.MetaFields.MetaFieldDefaultValue;

namespace Mars.Data.Repositories.Mappings;

internal static class MetaFieldMapping
{
    public static MetaFieldDto ToDto(this MetaFieldEntity entity)
        => new()
        {
            Id = entity.Id,
            Key = entity.Key,
            Title = entity.Title,
            Type = (MetaFieldType)entity.Type,

            Description = entity.Description,
            MaxValue = entity.MaxValue,
            MinValue = entity.MinValue,
            ModelName = entity.ModelName,
            Order = entity.Order,
            Tags = entity.Tags,

            Default = entity.Default?.ToDto(),
            Options = entity.Options,
            Disabled = entity.Disabled,
            Hidden = entity.Hidden,
            IsNullable = entity.IsNullable,
            IsMultiple = entity.IsMultiple,

            Variants = entity.Variants.ToDto(),
        };

    public static IReadOnlyCollection<MetaFieldDto> ToDto(this IEnumerable<MetaFieldEntity> entities)
        => entities.Select(ToDto).ToList();

    public static MetaFieldEntity ToEntity(this MetaFieldDto dto) => dto.ToEntity<MetaFieldEntity>();

    public static TField ToEntity<TField>(this MetaFieldDto dto) where TField : MetaFieldEntity, new()
        => new()
        {
            Id = dto.Id == Guid.Empty ? Guid.NewGuid() : dto.Id,
            Title = dto.Title,
            Key = MetaFieldKeyNormalizer.Normalize(dto.Key),
            Type = dto.Type.ToEntity(),
            MaxValue = dto.MaxValue,
            MinValue = dto.MinValue,
            Description = dto.Description,
            IsNullable = dto.IsNullable,
            IsMultiple = dto.IsMultiple,
            Default = dto.Default?.ToOwned(),
            Options = dto.Options,
            Order = dto.Order,
            Tags = dto.Tags.ToList(),
            Hidden = dto.Hidden,
            Disabled = dto.Disabled,
            Variants = dto.Variants?.ToEntity() ?? [],
            ModelName = dto.ModelName.AsNullIfEmpty(),
        };

    public static List<MetaFieldEntity> ToEntity(this IReadOnlyCollection<MetaFieldDto> entities)
        => entities.Select(ToEntity).ToList();

    public static List<TField> ToEntity<TField>(this IReadOnlyCollection<MetaFieldDto> entities)
        where TField : MetaFieldEntity, new()
        => entities.Select(ToEntity<TField>).ToList();

    public static EMetaFieldType ToEntity(this MetaFieldType dto)
        => (EMetaFieldType)(int)dto;

    public static DefaultValueContract ToDto(this DefaultValueOwned value)
        => new()
        {
            Bool = value.Bool,
            Int = value.Int,
            Float = value.Float,
            Decimal = value.Decimal,
            Long = value.Long,
            StringText = value.StringText,
            StringShort = value.StringShort,
            DateTime = value.DateTime,
            VariantId = value.VariantId,
            VariantsIds = value.VariantsIds,
            ModelId = value.ModelId,
        };

    public static DefaultValueOwned ToOwned(this DefaultValueContract value)
        => new()
        {
            Bool = value.Bool,
            Int = value.Int,
            Float = value.Float,
            Decimal = value.Decimal,
            Long = value.Long,
            StringText = value.StringText,
            StringShort = value.StringShort,
            DateTime = value.DateTime,
            VariantId = value.VariantId,
            VariantsIds = value.VariantsIds,
            ModelId = value.ModelId,
        };
}
