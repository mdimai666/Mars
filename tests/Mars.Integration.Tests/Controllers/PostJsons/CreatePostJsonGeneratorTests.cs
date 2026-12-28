using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostCategories;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Contracts.PostTypes;
using Mars.Cms.Host.Controllers;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.PostJsons;

/// <summary>Генераторы значений мета-полей (Options.generator) при создании поста</summary>
public class CreatePostJsonGeneratorTests : ApplicationTests
{
    const string _apiUrl = "/api/PostJson";

    public CreatePostJsonGeneratorTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    async Task<MetaFieldEntity> AddGeneratorFieldAsync(JsonObject generatorOptions)
    {
        var ef = AppFixture.MarsDbContext();
        var field = new MetaFieldEntity
        {
            Id = Guid.NewGuid(),
            PostType = new PostTypeEntity
            {
                Id = Guid.NewGuid(),
                TypeName = $"generated_{Guid.NewGuid():N}",
                Title = "Generated numbers",
                EnabledFeatures = [PostTypeConstants.Features.Category],
            },
            Title = "Number",
            Key = $"num_{Guid.NewGuid():N}"[..12],
            Type = EMetaFieldType.String,
            IsNullable = false, // обязательное — но с генератором, отсутствие значения в запросе не ошибка
            CreatedAt = DateTimeOffset.Now,
            Options = new JsonObject { ["generator"] = generatorOptions },
        };

        await ef.MetaFields.AddAsync(field);
        await ef.SaveChangesAsync();
        ef.ChangeTracker.Clear();
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        return field;
    }

    static async Task<PostJsonResponse> CreatePostJsonAsync(IFlurlClient client, string type, IReadOnlyCollection<Guid>? categoryIds = null)
    {
        var fixture = new Fixture().Customize(new FixtureCustomize());
        var request = fixture.Create<CreatePostJsonRequest>() with
        {
            Type = type,
            Status = null,
            Meta = null,
            CategoryIds = categoryIds,
        };

        var response = await client.Request(_apiUrl).AllowAnyHttpStatus().PostJsonAsync(request);
        if (response.StatusCode != StatusCodes.Status201Created)
            throw new InvalidOperationException($"create failed {(int)response.StatusCode}: {await response.GetStringAsync()}");
        return await response.GetJsonAsync<PostJsonResponse>();
    }

    [IntegrationFact]
    public async Task CreatePostJson_SequenceGenerator_FillsNumbersSequentially()
    {
        //Arrange
        _ = nameof(PostJsonController.Create);
        _ = nameof(MetaValuesGeneratorService);
        var client = AppFixture.GetClient();
        var field = await AddGeneratorFieldAsync(new JsonObject
        {
            ["type"] = MetaFieldGeneratorCatalog.Sequence,
            ["params"] = new JsonObject { ["prefix"] = "ВУ", ["paddingWidth"] = 4 },
        });

        //Act: обязательное поле без значения в запросе — генератор заполняет сам
        var first = await CreatePostJsonAsync(client, field.PostType!.TypeName);
        var second = await CreatePostJsonAsync(client, field.PostType.TypeName);

        //Assert
        first.Meta[field.Key].ToString().Should().Be("ВУ0001");
        second.Meta[field.Key].ToString().Should().Be("ВУ0002");
    }

    [IntegrationFact]
    public async Task CreatePostJson_SequenceGenerator_PrefixFromCategory()
    {
        //Arrange
        _ = nameof(PostJsonController.Create);
        var client = AppFixture.GetClient();

        var categorySlug = $"category-{Guid.NewGuid():N}";
        var field = await AddGeneratorFieldAsync(new JsonObject
        {
            ["type"] = MetaFieldGeneratorCatalog.Sequence,
            ["params"] = new JsonObject
            {
                ["prefix"] = "ОБЩ",
                ["paddingWidth"] = 3,
                ["categoryPrefixes"] = new JsonObject { [categorySlug] = "ПРЕ" },
            },
        });
        var typeName = field.PostType!.TypeName;
        var categoryRequest = _fixture.Create<CreatePostCategoryRequest>() with
        {
            Type = PostCategoryTypeEntity.DefaultTypeName,
            PostType = typeName,
            Slug = categorySlug,
            MetaValues = [],
        };
        var categoryResponse = await client.Request("/api/PostCategory").PostJsonAsync(categoryRequest);
        categoryResponse.StatusCode.Should().Be(StatusCodes.Status201Created);
        var category = await categoryResponse.GetJsonAsync<PostCategoryDetailResponse>();

        //Act: категория из словаря — её префикс; без категории — дефолтный
        var withCategory = await CreatePostJsonAsync(client, typeName, [category.Id]);
        var withoutCategory = await CreatePostJsonAsync(client, typeName);

        //Assert
        withCategory.Meta[field.Key].ToString().Should().Be("ПРЕ001");
        withoutCategory.Meta[field.Key].ToString().Should().Be("ОБЩ001");
    }
}
