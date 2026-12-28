using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Interfaces;
using Mars.Core.Extensions;
using Microsoft.CodeAnalysis.CSharp;

namespace Mars.MetaModelGenerator;

public class GenSourceCodeMaster
{
    public const string selectExpressionGetterName = PostQueryProjection.SelectorField;

    /// <summary>Generates a CLR model and its projection from the CMS query model.</summary>
    public string Generate(string newClassName, Type baseEntityType, MetaFieldDto[] metaFields,
                            DisplayAttribute? displayAttribute, IReadOnlyDictionary<string, MetaModelResolveTypeInfo>? metaModelTypesResolverDict)
    {
        var fields = metaFields.Select(f => new MtFieldInfo(f, metaModelTypesResolverDict)).ToList();
        var fieldsStr = string.Join("\n\n", fields);

        var selectExpression = GenSourceCodeMasterHelper.AddTabsToLines(SelectExpressionString(baseEntityType, fields, newClassName));

        var code = $$"""
            [Display(Name = {{SymbolDisplay.FormatLiteral(displayAttribute?.Name ?? "", true)}}, Description = {{SymbolDisplay.FormatLiteral(displayAttribute?.Description ?? "", true)}}, GroupName = {{SymbolDisplay.FormatLiteral(displayAttribute?.GroupName ?? "", true)}})]
            public partial class {{newClassName}} : global::{{baseEntityType.Namespace}}.{{baseEntityType.Name}}, {{nameof(IMtoMarker)}}
            {
                {{GenSourceCodeMasterHelper.AddTabsToLines(fieldsStr)}}

                // select expression
                {{selectExpression}}

            }
            """;

        return code;
    }

    public string SelectExpressionString(Type baseEntityType, IReadOnlyCollection<MtFieldInfo> metaFields, string newClassName)
    {
        var props = baseEntityType.GetProperties(BindingFlags.Public | BindingFlags.Instance);
        var propsStrings = props.Where(p => p.CanRead && p.CanWrite)
                                .Where(s => s.Name != nameof(PostQueryModel.MetaValues))
                                .Select(p => $"\t{p.Name} = post.{p.Name},").JoinStr("\n");

        var metaFieldStrings = metaFields.Select(f => $"{f.SelectExpressionRow()},").JoinStr("\n");

        metaFieldStrings = GenSourceCodeMasterHelper.AddTabsToLines(metaFieldStrings, 1);

        return $$"""
                public static readonly Expression<Func<{{baseEntityType.Name}}, {{newClassName}}>> {{selectExpressionGetterName}} = post => new {{newClassName}}
                {
                    // props
                    {{propsStrings}}

                    // meta fields
                    {{metaFieldStrings}}
                };
                """;
    }

}
