using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Extensions;

namespace Mars.Data.Repositories.Helpers;

internal static class CmsMetaJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new CmsTimestampConverter(), new DefaultValueConverter() },
    };

    private sealed class DefaultValueConverter : JsonConverter<MetaFieldDefaultValue>
    {
        public override MetaFieldDefaultValue? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => JsonSerializer.Deserialize<MetaFieldDefaultValue>(ref reader, PostTypeDefinitions.OwnedJson);

        public override void Write(Utf8JsonWriter writer, MetaFieldDefaultValue value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, value, PostTypeDefinitions.OwnedJson);
    }

    private sealed class CmsTimestampConverter : JsonConverter<DateTime>
    {
        public override DateTime Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetString() switch
            {
                "-infinity" => DateTime.MinValue,
                "infinity" => DateTime.MaxValue,
                _ => reader.GetDateTime(),
            };

        public override void Write(Utf8JsonWriter writer, DateTime value, JsonSerializerOptions options)
            => writer.WriteStringValue(value);
    }

    internal sealed record WriteValue(Guid? PostId, Guid Id, Guid MetaFieldId, MetaFieldType Type, int Index,
        bool? Bool, int? Int, long? Long, double? Float, decimal? Decimal, DateTime? DateTime,
        string? StringShort, string? StringText, Guid? VariantId, Guid[] VariantsIds, Guid? ModelId)
    {
        public static WriteValue FromQuery(ModifyMetaValueDetailQuery value)
            => new(null, value.Id, value.MetaFieldId, value.MetaField.Type, value.Index, value.Bool, value.Int,
                value.Long, value.Float, value.Decimal, value.DateTime, value.StringShort, value.StringText,
                value.VariantId, value.VariantsIds, value.ModelId);

        public static WriteValue FromGenerated(PostMetaValueUpsert item)
        {
            var field = item.MetaField;
            var row = new WriteValue(item.PostId, Guid.Empty, field.Id, field.Type, 0,
                null, null, null, null, null, null, null, null, null, [], null);
            if (item.Value is null)
            {
                if (!field.IsNullable) throw new ArgumentNullException(field.Key);
                return row;
            }

            return (field.Type, item.Value) switch
            {
                (MetaFieldType.String, string value) => row with { StringShort = value.Left(255) },
                (MetaFieldType.Text, string value) => row with { StringText = value },
                (MetaFieldType.Bool, bool value) => row with { Bool = value },
                (MetaFieldType.Int, int value) => row with { Int = value },
                (MetaFieldType.Long, long value) => row with { Long = value },
                (MetaFieldType.Float, double value) => row with { Float = value },
                (MetaFieldType.Decimal, decimal value) => row with { Decimal = value },
                (MetaFieldType.DateTime, DateTime value) => row with { DateTime = value },
                (MetaFieldType.Select, Guid value) => row with { VariantId = value },
                (MetaFieldType.SelectMany, IEnumerable<Guid> values) => row with { VariantsIds = values.ToArray() },
                (_, Guid value) when field.IsTypeRelation => row with { ModelId = value },
                _ => throw new ArgumentException($"Cannot set {field.Type} to {item.Value.GetType().Name}."),
            };
        }
    }

    internal static string WriteValues(IEnumerable<WriteValue> values)
        => JsonSerializer.Serialize(values.Select(value => new
        {
            Id = value.Id == Guid.Empty ? Guid.CreateVersion7() : value.Id,
            value.PostId, value.MetaFieldId, value.Type, value.Index, value.Bool, value.Int, value.Long, value.Float,
            value.Decimal, DateTime = FormatTimestamp(value.DateTime), value.StringShort, value.StringText,
            value.VariantId, value.VariantsIds, value.ModelId,
        }), Options);

    private static string? FormatTimestamp(DateTime? value) => value switch
    {
        null => null,
        { } date when date == DateTime.MinValue => "-infinity",
        { } date when date == DateTime.MaxValue => "infinity",
        { } date => date.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
    };

    internal sealed record Value(
        Guid Id, int Index, bool? Bool, int? Int, long? Long, double? Float, decimal? Decimal, DateTime? DateTime,
        string? StringShort, string? StringText, Guid? VariantId, Guid[] VariantsIds, Guid? ModelId, MetaFieldDto? MetaField)
    {
        public MetaValueDetailDto ToDetail(MetaFieldDto? field = null) => new()
        {
            Id = Id, Index = Index, Bool = Bool, Int = Int, Long = Long, Float = Float, Decimal = Decimal,
            DateTime = DateTime, StringShort = StringShort, StringText = StringText, VariantId = VariantId,
            VariantsIds = VariantsIds, ModelId = ModelId, MetaField = field ?? MetaField!,
        };

        public MetaValueDto ToDto(bool preserveVariantOrder)
        {
            var field = MetaField!;
            var variants = field.Variants ?? [];
            object? value = field.Type switch
            {
                MetaFieldType.Select => variants.FirstOrDefault(variant => variant.Id == VariantId),
                MetaFieldType.SelectMany when preserveVariantOrder => VariantsIds.Select(id => variants.FirstOrDefault(variant => variant.Id == id))
                    .OfType<MetaFieldVariantDto>().ToArray(),
                MetaFieldType.SelectMany => variants.Where(variant => VariantsIds.Contains(variant.Id)).ToArray(),
                _ => ToDetail().GetValueSimple(field.Type),
            };
            return new()
            {
                Id = Id, Index = Index, Type = field.Type, VariantId = VariantId, VariantsIds = VariantsIds,
                ModelId = ModelId, MetaField = field, Value = value,
            };
        }
    }

    public static IReadOnlyDictionary<string, MetaValueDto> ToDictionary(IEnumerable<Value> values, bool preserveVariantOrder)
        => values.GroupBy(value => value.MetaField!.Key).ToDictionary(group => group.Key, group =>
        {
            var rows = group.OrderBy(value => value.Index).ThenBy(value => value.Id)
                .Select(value => value.ToDto(preserveVariantOrder)).ToArray();
            return rows.Length == 1 ? rows[0] : rows[0] with { MultiValues = rows };
        });
}
