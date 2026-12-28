using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.QueryLang.Services;
using Mars.Test.Common.Constants;
using Microsoft.Extensions.DependencyInjection;
using Test.Mars.MetaModelGenerator.Fixtures;

namespace Test.Mars.MetaModelGenerator;

public class ModelEfRequestManualTests(ApplicationFixture appFixture) : MetaModelGeneratorTests(appFixture)
{
    [IntegrationFact]
    public async Task Handle_PostTypeWithMetaFields_MapsStringAndVariants()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var scope = AppFixture.ServiceProvider.CreateScope();
        var services = scope.ServiceProvider;
        var types = services.GetRequiredService<IPostTypeRepository>();
        var posts = services.GetRequiredService<IPostRepository>();

        const string typeName = "manualProjection";
        var text = GenSourceCodeMasterTests.Field("str1", MetaFieldType.String);
        var variants = new[] { Variant("first"), Variant("second") };
        var choice = GenSourceCodeMasterTests.Field("select1", MetaFieldType.Select) with { Variants = variants };
        var choices = GenSourceCodeMasterTests.Field("select_many1", MetaFieldType.SelectMany) with { Variants = variants };
        await types.Create(new()
        {
            TypeName = typeName, Title = typeName, Tags = [], EnabledFeatures = [], Disabled = false,
            Visibility = PostTypeVisibility.Public, PostStatusList = [], MetaFields = [text, choice, choices],
        }, cancellationToken);

        await CreatePost("v1");
        var secondId = await CreatePost("v2");
        services.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();
        var handler = services.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();

        var result = await handler.Handle($"""{typeName}.FirstOrDefault(str1 == "v2")""", new(), cancellationToken);
        var post = result.Should().BeAssignableTo<PostQueryModel>().Which;
        post.Id.Should().Be(secondId);
        post.GetType().GetProperty(text.Key)!.GetValue(post).Should().Be("v2");
        post.GetType().GetProperty(choice.Key)!.GetValue(post).Should().BeEquivalentTo(variants[1]);
        post.GetType().GetProperty(choices.Key)!.GetValue(post).Should().BeEquivalentTo(variants);

        Task<Guid> CreatePost(string value) => posts.Create(new()
        {
            Type = typeName, Title = value, Slug = value, UserId = UserConstants.TestUserId,
            Tags = [], Content = null, Excerpt = null, LangCode = "", Status = null, CategoryIds = [],
            MetaValues =
            [
                ModifyMetaValueDetailQuery.GetBlank(text) with { StringShort = value },
                ModifyMetaValueDetailQuery.GetBlank(choice) with { VariantId = variants[1].Id },
                ModifyMetaValueDetailQuery.GetBlank(choices) with { VariantsIds = [variants[0].Id, variants[1].Id] },
            ],
        }, cancellationToken);
    }

    private static MetaFieldVariantDto Variant(string key)
        => new() { Id = Guid.NewGuid(), Key = key, Title = key, Value = 1, Tags = [], Disable = false };
}
