using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.MetaModelGenerator;
using Mars.Test.Common.Constants;
using Microsoft.Extensions.DependencyInjection;
using Test.Mars.MetaModelGenerator.Fixtures;

namespace Test.Mars.MetaModelGenerator;

public class ModelEfRequestRuntimeCompiledTests(ApplicationFixture appFixture) : MetaModelGeneratorTests(appFixture)
{
    [IntegrationTheory]
    [InlineData(MetaFieldType.Bool)]
    [InlineData(MetaFieldType.Int)]
    [InlineData(MetaFieldType.Long)]
    [InlineData(MetaFieldType.Float)]
    [InlineData(MetaFieldType.Decimal)]
    [InlineData(MetaFieldType.DateTime)]
    [InlineData(MetaFieldType.String)]
    [InlineData(MetaFieldType.Text)]
    [InlineData(MetaFieldType.Select)]
    [InlineData(MetaFieldType.SelectMany)]
    public async Task Project_PostFromSql_ExposesTypedValue(MetaFieldType type)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var field = GenSourceCodeMasterTests.Field("typed_value", type);
        var variants = new[] { Variant("first"), Variant("second") };
        if (type is MetaFieldType.Select or MetaFieldType.SelectMany)
            field = field with { Variants = variants };

        var value = ModifyMetaValueDetailQuery.GetBlank(field);
        (object Expected, ModifyMetaValueDetailQuery Query) configured = type switch
        {
            MetaFieldType.Bool => (true, value with { Bool = true }),
            MetaFieldType.Int => (12, value with { Int = 12 }),
            MetaFieldType.Long => (13L, value with { Long = 13L }),
            MetaFieldType.Float => (14.5, value with { Float = 14.5 }),
            MetaFieldType.Decimal => (15.25m, value with { Decimal = 15.25m }),
            MetaFieldType.DateTime => (new DateTime(2026, 3, 1), value with { DateTime = new DateTime(2026, 3, 1) }),
            MetaFieldType.String => ("short", value with { StringShort = "short" }),
            MetaFieldType.Text => ("long text", value with { StringText = "long text" }),
            MetaFieldType.Select => (variants[1], value with { VariantId = variants[1].Id }),
            MetaFieldType.SelectMany => (variants, value with { VariantsIds = variants.Select(variant => variant.Id).ToArray() }),
            _ => throw new ArgumentOutOfRangeException(nameof(type)),
        };

        using var scope = AppFixture.ServiceProvider.CreateScope();
        var types = scope.ServiceProvider.GetRequiredService<IPostTypeRepository>();
        var posts = scope.ServiceProvider.GetRequiredService<IPostRepository>();
        var queryRepository = scope.ServiceProvider.GetRequiredService<IPostQueryRepository>();
        const string typeName = "typed-value";
        await types.Create(new()
        {
            TypeName = typeName, Title = "Typed value", Tags = [], EnabledFeatures = [], Disabled = false,
            Visibility = PostTypeVisibility.Public, PostStatusList = [], MetaFields = [field],
        }, cancellationToken);
        var postId = await posts.Create(new()
        {
            Type = typeName, Title = "Test post", Slug = "test-post", UserId = UserConstants.TestUserId,
            Tags = [], Content = null, Excerpt = null, LangCode = "", Status = null, CategoryIds = [], MetaValues = [configured.Query],
        }, cancellationToken);

        var compiler = new RuntimeMetaTypeCompiler();
        var typesByName = await compiler.Compile([new("TypedValueMto", typeof(PostQueryModel), [field], new())], null);
        var modelType = typesByName["TypedValueMto"];
        var rows = await queryRepository.ReadAsync(typeName, [postId], cancellationToken);

        var projected = PostQueryProjection.Apply(rows, modelType).Cast<PostQueryModel>().Single();
        projected.Id.Should().Be(postId);
        projected.Title.Should().Be("Test post");
        modelType.GetProperty(field.Key)!.GetValue(projected).Should().BeEquivalentTo(configured.Expected);
    }

    private static MetaFieldVariantDto Variant(string key)
        => new() { Id = Guid.NewGuid(), Key = key, Title = key, Value = 1, Tags = [], Disable = false };
}
