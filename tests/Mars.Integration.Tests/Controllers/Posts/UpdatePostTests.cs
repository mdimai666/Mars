using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Cms.Host.Controllers;
using Mars.Data.Entities;
using Mars.Data.Repositories;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Extensions;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.Posts;

/// <seealso cref="Mars.Cms.Host.Controllers.PostController"/>
public sealed class UpdatePostTests : ApplicationTests
{
    const string _apiUrl = "/api/Post";

    public UpdatePostTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task UpdatePost_ValidRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostController.Update);
        _ = nameof(PostRepository.Update);
        var client = AppFixture.GetClient();

        var createdPost = _fixture.Create<PostEntity>();
        var ef = AppFixture.MarsDbContext();
        var metaFields = _fixture.CreateMany<MetaFieldEntity>(3).ToList();
        foreach (var field in metaFields) field.IsNullable = true;
        var postType = ef.PostTypes.Include(s => s.MetaFields).First(s => s.TypeName == "post");
        postType.MetaFields = metaFields;
        ef.MetaFields.AddRange(metaFields);
        var metaValues = metaFields.Select(mf =>
        {
            var mv = _fixture.MetaValueEntity<PostMetaValueEntity>(mf.Id, mf.Type);
            mv.MetaField = mf;
            mv.Post = createdPost;
            return mv;
        }).ToList();
        ef.Posts.Add(createdPost);
        var categories = _fixture.CreateMany<PostCategoryEntity>(3).ToList();
        ef.PostCategories.AddRange(categories);
        if (!postType.EnabledFeatures.Contains(PostTypeConstants.Features.Category))
            postType.EnabledFeatures.Add(PostTypeConstants.Features.Category);
        await ef.SavePostsWithMetaAsync(metaValues);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var metaValueUpdates = metaValues.Select((mv, i) => _fixture.UpdateSimpleCreateMetaValueRequest(i != 0 ? mv.Id : Guid.NewGuid(), mv.MetaField.Id, mv.MetaField.Type)).ToArray();

        var post = _fixture.Create<UpdatePostRequest>() with
        {
            Id = createdPost.Id,
            Type = "post",
            MetaValues = metaValueUpdates,
            CategoryIds = categories.Take(2).Select(s => s.Id).ToList(),
        };

        //Act
        var result = await client.Request(_apiUrl).PutJsonAsync(post).CatchUserActionError().ReceiveJson<PostDetailResponse>();

        //Assert
        result.Should().NotBeNull();

        ef.ChangeTracker.Clear();
        var dbPost = ef.Posts.Include(s => s.MetaValues)
                                .Include(s => s.Categories)
                                .FirstOrDefault(s => s.Id == post.Id);
        dbPost.Should().NotBeNull();

        dbPost.Should().BeEquivalentTo(post, options => options
            .ComparingRecordsByValue()
            .ComparingByMembers<UpdatePostRequest>()
            .Excluding(s => s.MetaValues)
            .ExcludingMissingMembers());

        dbPost.MetaValues.Should().HaveCount(metaValueUpdates.Length).And.AllSatisfy(e =>
        {
            var req = post.MetaValues.Single(s => s.MetaFieldId == e.MetaFieldId);
            e.Should().BeEquivalentTo(req, options => options
                .ComparingRecordsByValue()
                .ComparingByMembers<UpdateMetaValueRequest>()
                .Excluding(s => s.Id)
                //.Excluding(s => s.DateTime)
                .ExcludingMissingMembers());
            //e.DateTime.Date.ToString("g").Should().Be(req.DateTime.Date.ToString("g"));

        });

        dbPost.Categories!.Select(s => s.Id).Should().BeEquivalentTo(post.CategoryIds);
    }

    [IntegrationFact]
    public async Task UpdatePost_InvalidModelRequest_ValidateError()
    {
        //Arrange
        _ = nameof(PostController.Update);
        _ = nameof(PostService.Update);
        _ = nameof(UpdatePostQueryValidator);
        var client = AppFixture.GetClient();

        var updatePostRequest = _fixture.Create<UpdatePostRequest>();
        updatePostRequest = updatePostRequest with
        {
            //Title = string.Empty,
            Type = "invalid_type",
        };

        //Act
        var result = await client.Request(_apiUrl).PutJsonAsync(updatePostRequest).ReceiveValidationError();

        //Assert
        result.Errors.ValidateSatisfy(new()
        {
            [nameof(UpdatePostRequest.Type)] = ["*exist*"],
        });
    }

}
