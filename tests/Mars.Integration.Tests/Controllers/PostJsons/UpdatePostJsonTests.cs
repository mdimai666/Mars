using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostJsons;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Host.Controllers;
using Mars.Data.Entities;
using Mars.Data.Repositories;
using Mars.Data.Repositories.Mappings;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Extensions;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.PostJsons;

public class UpdatePostJsonTests : ApplicationTests
{
    const string _apiUrl = "/api/PostJson";

    public UpdatePostJsonTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task UpdatePostJson_Request_Unauthorized()
    {
        //Arrange
        _ = nameof(PostJsonController.Update);
        _ = nameof(PostJsonService.Update);
        var client = AppFixture.GetClient(true);

        var postRequest = _fixture.Create<UpdatePostJsonRequest>();

        //Act
        var result = await client.Request(_apiUrl).AllowAnyHttpStatus().PutJsonAsync(postRequest);

        //Assert
        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [IntegrationFact]
    public async Task UpdatePostJson_ValidRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostJsonController.Update);
        _ = nameof(PostJsonService.Update);
        var client = AppFixture.GetClient();

        var createdPost = _fixture.Create<PostEntity>();
        var ef = AppFixture.MarsDbContext();
        var metaFields = _fixture.CreateMany<MetaFieldEntity>(3).ToList();
        foreach (var field in metaFields) field.IsNullable = true;
        var postType = ef.PostTypes.Include(s => s.MetaFields).First(s => s.TypeName == "post");
        postType.MetaFields = metaFields;
        ef.MetaFields.AddRange(metaFields);
        var metaValues = metaFields.ConvertAll(mf =>
        {
            var mv = _fixture.MetaValueEntity<PostMetaValueEntity>(mf.Id, mf.Type);
            mv.MetaField = mf;
            mv.Post = createdPost;
            return mv;
        });
        ef.Posts.Add(createdPost);
        await ef.SavePostsWithMetaAsync(metaValues);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var metaValuesQuery = metaValues.Select(s => ModifyMetaValueDetailQuery.GetBlank(s.MetaField!.ToDto(), s.Id).SetMetaValue(_fixture)).ToList();
        var metaValuesUpdateList = metaValuesQuery.ToDictionary(s => s.MetaField.Key, s => (JsonNode)JsonValue.Create(s.GetValueSimple())!);

        var post = _fixture.Create<UpdatePostJsonRequest>() with
        {
            Id = createdPost.Id,
            ExpectedVersion = createdPost.Version,
            Meta = metaValuesUpdateList!
        };

        //Act
        var res = await client.Request(_apiUrl).PutJsonAsync(post).CatchUserActionError();
        var result = await res.GetJsonAsync<PostJsonResponse>();

        //Assert
        ef.ChangeTracker.Clear();
        res.StatusCode.Should().Be(StatusCodes.Status200OK);
        result.Should().NotBeNull();
        var dbPost = ef.Posts.Include(s => s.MetaValues!)
                                .ThenInclude(s => s.MetaField)
                                .FirstOrDefault(s => s.Id == post.Id);
        dbPost.Should().NotBeNull();

        dbPost.Should().BeEquivalentTo(post, options => options
            .ComparingRecordsByValue()
            .ComparingByMembers<UpdatePostJsonRequest>()
            .Excluding(s => s.Meta)
            .ExcludingMissingMembers());
        dbPost.MetaValues.Count.Should().Be(metaValuesQuery.Count);
        dbPost.MetaValues.Should().AllSatisfy(e =>
        {
            var expectValue = metaValuesQuery.First(s => s.MetaField.Key == e.MetaField.Key);
            var current = e.Get();
            var expect = expectValue.GetValueSimple();
            current.Should().BeEquivalentTo(expect);

            e.ToDto().Should().BeEquivalentTo(expectValue, options => options
                .ComparingRecordsByValue()
                .ComparingByMembers<MetaValueDetailBase>()
                .Excluding(s => s.Id)
                .Excluding(s => s.MetaField)
                .ExcludingMissingMembers());
        });
    }

    [IntegrationFact]
    public async Task UpdatePostJson_UpdateNonWrittedValueMetaValueRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostJsonController.Update);
        _ = nameof(PostJsonService.Update);
        var client = AppFixture.GetClient();

        var ef = AppFixture.MarsDbContext();
        var createdPost = _fixture.Create<PostEntity>();
        ef.Posts.Add(createdPost);
        var postType = ef.PostTypes.Include(s => s.MetaFields).First(s => s.TypeName == "post");
        var metaFields = _fixture.CreateMany<MetaFieldEntity>(3).ToList();
        foreach (var field in metaFields) field.IsNullable = true;
        postType.MetaFields = metaFields;
        ef.MetaFields.AddRange(metaFields);
        ef.SaveChanges();
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var metaValues = metaFields.ConvertAll(mf =>
        {
            var mv = _fixture.MetaValueEntity<PostMetaValueEntity>(mf.Id, mf.Type);
            mv.MetaField = mf;
            return mv;
        });
        var metaValuesQuery = metaValues.Select(s => ModifyMetaValueDetailQuery.GetBlank(s.MetaField!.ToDto(), s.Id).SetMetaValue(_fixture)).ToList();
        var metaValuesUpdateList = metaValuesQuery.ToDictionary(s => s.MetaField.Key, s => (JsonNode)JsonValue.Create(s.GetValueSimple())!);

        var post = _fixture.Create<UpdatePostJsonRequest>() with
        {
            Id = createdPost.Id,
            ExpectedVersion = createdPost.Version,
            Meta = metaValuesUpdateList!
        };

        //Act
        var res = await client.Request(_apiUrl).PutJsonAsync(post).CatchUserActionError();
        var result = await res.GetJsonAsync<PostJsonResponse>();

        //Assert
        ef.ChangeTracker.Clear();
        res.StatusCode.Should().Be(StatusCodes.Status200OK);
        result.Should().NotBeNull();
        var dbPost = ef.Posts.Include(s => s.MetaValues!)
                                .ThenInclude(s => s.MetaField)
                                .FirstOrDefault(s => s.Id == post.Id);
        dbPost.Should().NotBeNull();

        dbPost.Should().BeEquivalentTo(post, options => options
            .ComparingRecordsByValue()
            .ComparingByMembers<UpdatePostJsonRequest>()
            .Excluding(s => s.Meta)
            .ExcludingMissingMembers());
        dbPost.MetaValues.Count.Should().Be(metaValuesQuery.Count);
        dbPost.MetaValues.Should().AllSatisfy(e =>
        {
            var expectValue = metaValuesQuery.First(s => s.MetaField.Key == e.MetaField.Key);
            var current = e.Get();
            var expect = expectValue.GetValueSimple();
            current.Should().BeEquivalentTo(expect);

            e.ToDto().Should().BeEquivalentTo(expectValue, options => options
                .ComparingRecordsByValue()
                .ComparingByMembers<MetaValueDetailBase>()
                .Excluding(s => s.Id)
                .Excluding(s => s.MetaField)
                .ExcludingMissingMembers());
        });
    }

    [IntegrationFact]
    public async Task UpdatePostJson_ValidateQueryValidator_Fails()
    {
        //Arrange
        _ = nameof(PostRepository.Update);
        _ = nameof(PostJsonController.Update);
        _ = nameof(UpdatePostJsonQueryValidator);
        var client = AppFixture.GetClient();

        var createdPost = _fixture.Create<PostEntity>();
        var ef = AppFixture.MarsDbContext();
        ef.Posts.Add(createdPost);
        ef.SaveChanges();

        var request = _fixture.Create<UpdatePostJsonRequest>() with { Status = "invalid_status_name", Id = createdPost.Id, ExpectedVersion = createdPost.Version };

        //Act
        var validate = await client.Request(_apiUrl).PutJsonAsync(request).ReceiveValidationError();

        //Assert
        validate.Errors.Should().HaveCount(1);
        validate.Errors.ElementAt(0).Key.Should().Be(nameof(UpdatePostJsonRequest.Status));
    }
}
