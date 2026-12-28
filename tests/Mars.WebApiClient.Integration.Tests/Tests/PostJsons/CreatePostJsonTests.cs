using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.WebApiClient.Integration.Tests.GeneralTestAbstractions;
using Mars.WebApiClient.Interfaces;

namespace Mars.WebApiClient.Integration.Tests.Tests.PostJsons;

public class CreatePostJsonTests : BaseWebApiClientTests
{
    private const string PostTypeName = "post_json";
    GeneralCreateTests<PostEntity, CreatePostJsonRequest, PostJsonResponse> _createTest;

    public CreatePostJsonTests(ApplicationFixture appFixture) : base(appFixture)
    {

        _createTest = new(this, (client, req) => client.PostJson.Create(req));
    }

    [IntegrationFact]
    public async Task CreatePostJson_Request_Unauthorized()
    {
        await _createTest.ValidRequest_Unauthorized();
    }

    [IntegrationFact]
    public async Task CreatePostJson_ValidRequest_Succeeds()
    {
        //Arrange
        _ = nameof(IPostJsonServiceClient.Create);
        var client = GetWebApiClient();
        await CreatePostTypeAsync(client);
        var request = new CreatePostJsonRequest
        {
            Type = PostTypeName,
            Title = "Post with an integer field",
            Slug = "post-with-integer-field",
            Meta = new Dictionary<string, JsonNode>
            {
                ["int1"] = JsonValue.Create(42)!
            }
        };

        //Act
        var created = await client.PostJson.Create(request);

        //Assert
        var saved = await client.PostJson.Get(created.Id);
        saved.Should().NotBeNull();
        ((JsonElement)saved!.Meta["int1"]!).GetInt32().Should().Be(42);
    }

    [IntegrationFact]
    public void CreatePostJson_InvalidModelRequest_ValidateError()
    {
        _createTest.InvalidModelRequest_ValidateError(req => req with { Title = string.Empty }, "Title");
    }

    [IntegrationFact]
    public async Task CreatePostJson_FromJson_Succeeds()
    {
        //Arrange
        _ = nameof(IPostJsonServiceClient.Create);
        var client = GetWebApiClient();
        await CreatePostTypeAsync(client);

        var json = $$"""
            {
                "title": "Title 1",
                "type": "{{PostTypeName}}",
                "meta": {
                    "int1": 123
                }
            }
            """;
        var request = JsonSerializer.Deserialize<CreatePostJsonRequest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        //Act
        var result = await client.PostJson.Create(request);

        //Assert
        ((JsonElement)result.Meta["int1"]!).GetInt32().Should().Be(123);

    }

    private static Task CreatePostTypeAsync(IMarsWebApiClient client) => client.PostType.Create(new CreatePostTypeRequest
    {
        Id = Guid.NewGuid(),
        Title = "JSON posts",
        TypeName = PostTypeName,
        Tags = [],
        PostStatusList = [],
        EnabledFeatures = [],
        Disabled = false,
        Visibility = PostTypeVisibility.Public,
        MetaFields =
        [
            new CreateMetaFieldRequest
            {
                Id = Guid.NewGuid(),
                Title = "Int 1",
                Key = "int1",
                Type = MetaFieldType.Int,
                MinValue = null,
                MaxValue = null,
                Description = "",
                IsNullable = false,
                IsMultiple = false,
                Default = null,
                Options = null,
                Order = 0,
                Tags = [],
                Hidden = false,
                Disabled = false,
                ModelName = null,
                Variants = [],
            },
        ],
    });
}
