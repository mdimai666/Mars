using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Host.Controllers;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.AspNetCore.Http;
using Mars.Integration.Tests.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.PostJsons;

public class GetPostJsonTests : ApplicationTests
{
    const string _apiUrl = "/api/PostJson";

    public GetPostJsonTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task GetPostJson_ValidRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostJsonController.Get);
        _ = nameof(PostJsonService.GetDetail);
        var client = AppFixture.GetClient();

        var createdPost = _fixture.Create<PostEntity>();

        var ef = AppFixture.MarsDbContext();
        await ef.Posts.AddAsync(createdPost);
        await ef.SaveChangesAsync();

        var postTypeId = createdPost.Id;

        //Act
        var result = await client.Request(_apiUrl, postTypeId).GetJsonAsync<PostJsonResponse>();

        //Assert
        result.Should().NotBeNull();
    }

    [IntegrationFact]
    public async Task GetPostJson_WithReverseRelation_ReturnsCurrentCmsTarget()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var db = AppFixture.MarsDbContext();
        var userId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken);
        var parentType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "manufacturer", Title = "Manufacturer" };
        var childType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var manufacturer = new MetaFieldEntity
        {
            PostType = childType, Key = "manufacturer", Title = "Manufacturer",
            Type = EMetaFieldType.Relation, ModelName = "Post.manufacturer", IsNullable = true,
        };
        db.MetaFields.Add(new MetaFieldEntity
        {
            PostType = parentType, Key = "products", Title = "Products", Type = EMetaFieldType.Query,
            Options = new MetaFieldQueryDefinition { Target = "Post.product", BackReferenceKey = manufacturer.Key }.ToOptions(),
        });
        var original = Post(parentType, "original");
        var current = Post(parentType, "current");
        var child = Post(childType, "child");
        db.Posts.AddRange(original, current, child);
        db.MetaFields.Add(manufacturer);
        await db.SavePostsWithMetaAsync([
            new() { Post = child, MetaField = manufacturer, Type = EMetaFieldType.Relation, ModelId = original.Id },
        ], cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE cms.post_reference_values SET target_post_id = {current.Id}
            WHERE post_id = {child.Id} AND field_id = {manufacturer.Id}
            """, cancellationToken);

        var result = await client.Request(_apiUrl, current.Id).GetJsonAsync<JsonObject>();
        result["meta"]!["products"]!.AsArray().Should().ContainSingle()
            .Which!["id"]!.GetValue<Guid>().Should().Be(child.Id);

        var previous = await client.Request(_apiUrl, original.Id).GetJsonAsync<JsonObject>();
        previous["meta"]!["products"]!.AsArray().Should().BeEmpty();

        PostEntity Post(PostTypeEntity type, string slug) => new()
        {
            Id = Guid.NewGuid(), PostType = type, UserId = userId, Slug = slug, Title = slug,
        };
    }

    [IntegrationFact]
    public async Task GetPostJsonBySlug_ValidRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostJsonController.GetBySlug);
        _ = nameof(PostJsonService.GetDetailBySlug);
        var client = AppFixture.GetClient();

        var createdPost = _fixture.Create<PostEntity>();

        var ef = AppFixture.MarsDbContext();
        await ef.Posts.AddAsync(createdPost);
        await ef.SaveChangesAsync();

        //Act
        var typeName = "post";
        var result = await client.Request(_apiUrl, $"by-type/{typeName}/item/{createdPost.Slug}")
                                .GetJsonAsync<PostJsonResponse>();

        //Assert
        result.Should().NotBeNull();
    }

    [IntegrationFact]
    public async Task GetPostJson_InvalidModelRequest_Fail404()
    {
        //Arrange
        _ = nameof(PostJsonController.Get);
        _ = nameof(PostJsonService.GetDetail);
        var client = AppFixture.GetClient();
        var invalidPostId = Guid.NewGuid();

        //Act
        var result = await client.Request(_apiUrl).AppendPathSegment(invalidPostId)
                        .AllowAnyHttpStatus().SendAsync(HttpMethod.Get);

        //Assert
        result.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [IntegrationFact]
    public async Task ListPostJson_Request_Succeeds()
    {
        //Arrange
        _ = nameof(PostJsonController.List);
        _ = nameof(PostJsonService.List);
        var client = AppFixture.GetClient();

        var createdPosts = _fixture.CreateMany<PostEntity>(3);

        var ef = AppFixture.MarsDbContext();
        await ef.Posts.AddRangeAsync(createdPosts);
        await ef.SaveChangesAsync();

        var expectCount = createdPosts.Count();

        //Act
        var result = await client.Request(_apiUrl, $"by-type/{("post")}/list/offset").GetJsonAsync<ListDataResult<PostJsonResponse>>();

        //Assert
        result.Should().NotBeNull();
        result.Items.Count().Should().BeGreaterThanOrEqualTo(expectCount);
    }

    [IntegrationFact]
    public async Task ListPostJson_SearchRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostJsonController.List);
        _ = nameof(PostJsonService.List);
        var client = AppFixture.GetClient();

        var searchString = $"{Guid.NewGuid()}";
        var searchTitleString = $"nonUsePart_{searchString}";

        var createdPosts = _fixture.CreateMany<PostEntity>(3);
        createdPosts.ElementAt(0).Title = searchTitleString;

        var ef = AppFixture.MarsDbContext();
        await ef.Posts.AddRangeAsync(createdPosts);
        await ef.SaveChangesAsync();

        var expectPostId = createdPosts.ElementAt(0).Id;

        var request = new ListPostQueryRequest() { Search = searchString };

        //Act
        var result = await client.Request(_apiUrl, $"by-type/{("post")}/list/offset")
                                    .AppendQueryParam(request)
                                    .GetJsonAsync<ListDataResult<PostJsonResponse>>();

        //Assert
        result.Should().NotBeNull();
        result.Items.Count().Should().Be(1);
        result.Items.ElementAt(0).Id.Should().Be(expectPostId);
    }

    [IntegrationFact]
    public async Task GetPostJson_OptionalPrice_DistinguishesMissingValueFromZero()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var client = AppFixture.GetClient();
        await using var db = AppFixture.MarsDbContext();
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "priceditem", Title = "Item" };
        db.MetaFields.Add(new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Title = "Price", Key = "price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        });
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var missing = await CreateAndReadAsync("Unpriced", new());
        var free = await CreateAndReadAsync("Free", new() { ["price"] = 0 });

        missing.Should().NotContainKey("price");
        free["price"]!.GetValue<decimal>().Should().Be(0m);

        async Task<JsonObject> CreateAndReadAsync(string title, Dictionary<string, JsonNode> meta)
        {
            var request = new CreatePostJsonRequest { Type = type.TypeName, Title = title, Meta = meta };
            var created = await client.Request(_apiUrl).PostJsonAsync(request).ReceiveJson<PostJsonResponse>();
            var result = await client.Request(_apiUrl, created.Id).GetJsonAsync<JsonObject>();
            return result["meta"]!.AsObject();
        }
    }

}
