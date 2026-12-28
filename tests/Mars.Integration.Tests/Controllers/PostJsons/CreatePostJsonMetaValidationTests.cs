using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Host.Controllers;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.PostJsons;

/// <summary>Валидация мета-значений (Options.validators) на пути записи JSON</summary>
public class CreatePostJsonMetaValidationTests : ApplicationTests
{
    const string _apiUrl = "/api/PostJson";

    public CreatePostJsonMetaValidationTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task CreatePostJson_UniqueMetaValue_ChecksCurrentTypedValue()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var db = AppFixture.MarsDbContext();
        var postType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "uniqueproduct", Title = "Product" };
        var code = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = postType, Title = "Code", Key = "code",
            Type = EMetaFieldType.String, IsNullable = true,
            Options = new JsonObject { ["validators"] = new JsonArray(new JsonObject { ["type"] = "unique" }) },
        };
        db.MetaFields.Add(code);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var created = await client.Request(_apiUrl).PostJsonAsync(Request("original")).ReceiveJson<PostJsonResponse>();
        // Both SQL identifiers consist of fixed prefixes and GUID hex digits.
        var update = $"UPDATE cms.post_type_{postType.Id:N} SET field_{code.Id:N} = {{0}} WHERE post_id = {{1}}";
        await db.Database.ExecuteSqlRawAsync(update, ["current", created.Id], cancellationToken);

        var duplicate = await client.Request(_apiUrl).AllowAnyHttpStatus().PostJsonAsync(Request("current"));
        duplicate.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var released = await client.Request(_apiUrl).PostJsonAsync(Request("original"));
        released.StatusCode.Should().Be(StatusCodes.Status201Created);

        CreatePostJsonRequest Request(string codeValue) => new()
        {
            Type = postType.TypeName, Title = $"Product {Guid.NewGuid():N}",
            Meta = new Dictionary<string, JsonNode> { [code.Key] = codeValue },
        };
    }

    [IntegrationFact]
    public async Task CreatePostJson_MetaValueAgainstValidator_RejectsInvalidAndAcceptsValid()
    {
        //Arrange
        _ = nameof(PostJsonController.Create);
        _ = nameof(MetaValuesValidator);
        var client = AppFixture.GetClient();

        var ef = AppFixture.MarsDbContext();
        var codeKey = $"code_{Guid.NewGuid():N}"[..12];
        var field = new MetaFieldEntity
        {
            Id = Guid.NewGuid(),
            Title = "Code",
            Key = codeKey,
            Type = EMetaFieldType.String,
            IsNullable = true,
            CreatedAt = DateTimeOffset.Now,
            Options = new JsonObject
            {
                ["validators"] = new JsonArray(new JsonObject
                {
                    ["type"] = "regex",
                    ["params"] = new JsonObject { ["pattern"] = @"^\d{3}$", ["message"] = "три цифры" },
                }),
            },
        };

        var postType = await ef.PostTypes.Include(s => s.MetaFields).FirstAsync(s => s.TypeName == "post");
        postType.MetaFields = [.. postType.MetaFields, field];
        await ef.MetaFields.AddAsync(field);
        await ef.SaveChangesAsync();
        ef.ChangeTracker.Clear();
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        //Act: значение не проходит регулярку — 400
        var invalid = _fixture.Create<CreatePostJsonRequest>() with
        {
            Type = "post",
            Meta = new Dictionary<string, JsonNode> { [codeKey] = "12" },
        };
        var invalidResult = await client.Request(_apiUrl).AllowAnyHttpStatus().PostJsonAsync(invalid);

        //Assert
        invalidResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        //Act: валидное значение — 200
        var valid = _fixture.Create<CreatePostJsonRequest>() with
        {
            Type = "post",
            Meta = new Dictionary<string, JsonNode> { [codeKey] = "123" },
        };
        var validResult = await client.Request(_apiUrl).AllowAnyHttpStatus().PostJsonAsync(valid);

        //Assert
        validResult.StatusCode.Should().Be(StatusCodes.Status201Created);
    }
}
