using System.Reflection;
using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Contracts.MetaFields;
using Mars.MetaModelGenerator;
using Test.Mars.MetaModelGenerator.Tools;

namespace Test.Mars.MetaModelGenerator;

public class GenSourceCodeMasterTests
{
    [Theory]
    [InlineData("mytype", "MytypeMto")]
    [InlineData("temp-page", "TempPageMto")]
    [InlineData("MyType", "MyTypeMto")]
    [InlineData("a_b-c", "ABCMto")]
    public void GetNormalizedTypeName_InvalidChars_PascalCasesSegments(string typeName, string expected)
    {
        GenSourceCodeMasterHelper.GetNormalizedTypeName(typeName).Should().Be(expected);
    }

    [Fact]
    public void Generate_CSharpKeywordKey_EscapedAndCompiles()
    {
        //Arrange — ключ метаполя становится именем свойства; ключевое слово C# должно экранироваться '@'
        MetaFieldDto[] metaFields = [Field("int", MetaFieldType.Int)];

        var master = new GenSourceCodeMaster();
        var newClassName = GenSourceCodeMasterHelper.GetNormalizedTypeName("MyType");

        //Act
        var code = master.Generate(newClassName, typeof(PostQueryModel), metaFields, new(), null);

        //Assert
        code.Should().Contain("public int? @int { get; set; }");
        code.Should().Contain("@int = post.MetaValues");
        code.Should().Contain("f.MetaField.Key == \"int\"");

        var metaType = TestingScriptCompiler.Compile(code, newClassName);
        metaType.GetProperty("int", BindingFlags.Instance | BindingFlags.Public).Should().NotBeNull();
    }

    [Fact]
    public void Generate_PrimitiveTypes_Succeeds()
    {
        //Arrange
        MetaFieldDto[] metaFields = [Field("str1", MetaFieldType.String), Field("int1", MetaFieldType.Int)];

        var master = new GenSourceCodeMaster();
        var newClassName = GenSourceCodeMasterHelper.GetNormalizedTypeName("MyType");

        //Act
        var code = master.Generate(newClassName, typeof(PostQueryModel), metaFields, new(), null);

        //Assert
        var metaType = TestingScriptCompiler.Compile(code, newClassName);

        metaFields.Should().AllSatisfy(mf => metaType.GetProperty(mf.Key, BindingFlags.Instance | BindingFlags.Public).Should().NotBeNull());
    }

    [Theory]
    [InlineData([MetaFieldType.Bool])]
    [InlineData([MetaFieldType.Int])]
    [InlineData([MetaFieldType.Long])]
    [InlineData([MetaFieldType.Float])]
    [InlineData([MetaFieldType.Decimal])]
    [InlineData([MetaFieldType.DateTime])]
    [InlineData([MetaFieldType.String])]
    [InlineData([MetaFieldType.Text])]
    public void Generate_AllPrimitiveTypes_Succeeds(MetaFieldType fieldType)
    {
        //Arrange
        MetaFieldDto[] metaFields = [Field("key_" + fieldType.ToString().ToLowerInvariant(), fieldType)];

        var master = new GenSourceCodeMaster();
        var newClassName = GenSourceCodeMasterHelper.GetNormalizedTypeName("MyType");

        //Act
        var code = master.Generate(newClassName, typeof(PostQueryModel), metaFields, new(), null);

        //Assert
        var metaType = TestingScriptCompiler.Compile(code, newClassName);

        metaFields.Should().AllSatisfy(mf => metaType.GetProperty(mf.Key, BindingFlags.Instance | BindingFlags.Public).Should().NotBeNull());
    }

    [Theory]
    [InlineData([MetaFieldType.Select])]
    [InlineData([MetaFieldType.SelectMany])]
    [InlineData([MetaFieldType.Image])]
    [InlineData([MetaFieldType.File])]
    [InlineData([MetaFieldType.Relation])]// add relation Post Post.page File and other, add Plugin
    public void Generate_AllNonPrimitiveTypes_Succeeds(MetaFieldType fieldType)
    {
        //Arrange
        _ = nameof(MtFieldInfo);
        var newClassName = GenSourceCodeMasterHelper.GetNormalizedTypeName("MyType");
        var key1 = "key_" + fieldType.ToString().ToLower();
        MetaFieldDto[] metaFields = [Field(key1, fieldType) with { ModelName = fieldType == MetaFieldType.Relation ? $"Post.{key1}" : null }];

        var master = new GenSourceCodeMaster();

        var metaModelTypesResolverDict = new Dictionary<string, MetaModelResolveTypeInfo>
        {
            //["Post.post"] = new(true, GenSourceCodeMasterHelper.GetNormalizedTypeName("post"), null),
            [$"Post.{key1}"] = new(true, newClassName, null),
        };

        //Act
        var code = master.Generate(newClassName, typeof(PostQueryModel), metaFields, new(), metaModelTypesResolverDict);

        //Assert
        var metaType = TestingScriptCompiler.Compile(code, newClassName);

        metaFields.Should().AllSatisfy(mf => metaType.GetProperty(mf.Key, BindingFlags.Instance | BindingFlags.Public).Should().NotBeNull());
    }

    internal static MetaFieldDto Field(string key, MetaFieldType type) => new()
    {
        Id = Guid.NewGuid(), Key = key, Title = key, Type = type, MaxValue = null, MinValue = null,
        Description = "", IsNullable = true, IsMultiple = false, Default = null, Options = null,
        Order = 0, Tags = [], Hidden = false, Disabled = false, Variants = [], ModelName = null,
    };
}
