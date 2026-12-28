using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using MetaFieldType = Mars.Cms.Contracts.MetaFields.MetaFieldType;
using Mars.Data.Entities;
using Microsoft.CodeAnalysis.CSharp;

namespace Mars.MetaModelGenerator;

public sealed class MtFieldInfo(MetaFieldDto metaField, IReadOnlyDictionary<string, MetaModelResolveTypeInfo>? relations)
{
    private string PropertyName => GenSourceCodeMasterHelper.EscapeCSharpKeyword(metaField.Key);
    private string KeyLiteral => SymbolDisplay.FormatLiteral(metaField.Key, quote: true);

    public override string ToString()
    {
        var declaration = metaField.IsTypeRelation
            ? $"public Guid? {PropertyName}Id {{ get; set; }}\n    public {RelationTypeName()}? {PropertyName} {{ get; set; }}"
            : $"public {PropertyTypeName()} {PropertyName} {{ get; set; }}";
        var label = SymbolDisplay.FormatLiteral(metaField.Title, quote: true);
        return $"[Display(Name = {label})]\n    {declaration}";
    }

    private string RelationTypeName()
    {
        if (metaField.Type is MetaFieldType.File or MetaFieldType.Image) return typeof(FileEntity).FullName!;

        var relation = metaField.ModelName is { } name ? relations?.GetValueOrDefault(name) : null;
        if (relation is null && metaField.ModelName?.StartsWith("Post.", StringComparison.Ordinal) == true)
            return typeof(PostQueryModel).FullName!;
        if (relation is null)
            throw new InvalidOperationException($"Model '{metaField.ModelName}' for field '{metaField.Key}' was not found.");

        return relation.IsMetaModel ? relation.MetaModelClassName! : relation.ExternalType!.FullName!;
    }

    private string PropertyTypeName() => metaField.Type switch
    {
        MetaFieldType.Bool => "bool?",
        MetaFieldType.Int => "int?",
        MetaFieldType.Long => "long?",
        MetaFieldType.Float => "double?",
        MetaFieldType.Decimal => "decimal?",
        MetaFieldType.DateTime => "DateTime?",
        MetaFieldType.String or MetaFieldType.Text => "string?",
        MetaFieldType.Select => "global::Mars.Cms.Abstractions.Dto.MetaFields.MetaFieldVariantDto?",
        MetaFieldType.SelectMany => "global::Mars.Cms.Abstractions.Dto.MetaFields.MetaFieldVariantDto[]",
        _ => throw new NotSupportedException($"Cannot generate a CLR property for {metaField.Type}."),
    };

    public string SelectExpressionRow()
    {
        var values = $"post.MetaValues.Where(f => f.MetaField.Key == {KeyLiteral})";
        if (metaField.Type == MetaFieldType.Select)
            return $"{PropertyName} = {values}.Select(f => f.MetaField.Variants!.FirstOrDefault(v => v.Id == f.VariantId)).FirstOrDefault()";
        if (metaField.Type == MetaFieldType.SelectMany)
            return $"{PropertyName} = {values}.SelectMany(f => f.MetaField.Variants!.Where(v => f.VariantsIds.Contains(v.Id))).ToArray()";

        var name = metaField.IsTypeRelation ? PropertyName + "Id" : PropertyName;
        return $"{name} = {values}.Select(f => f.{ValuePropertyName()}).FirstOrDefault()";
    }

    private string ValuePropertyName() => metaField.Type switch
    {
        MetaFieldType.String => nameof(MetaValueDetailBase.StringShort),
        MetaFieldType.Text => nameof(MetaValueDetailBase.StringText),
        MetaFieldType.Relation or MetaFieldType.File or MetaFieldType.Image => nameof(MetaValueDetailBase.ModelId),
        _ => metaField.Type.ToString(),
    };
}

public record MetaModelResolveTypeInfo(bool IsMetaModel, string? MetaModelClassName, Type? ExternalType);
