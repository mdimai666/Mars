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
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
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
            ExpectedVersion = createdPost.Version,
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
    public async Task UpdatePost_TwoOpenedForms_RejectsStalePriceAndPublishesOnlyCommittedUpdate()
    {
        var ct = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        await using var db = AppFixture.MarsDbContext();
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "price_form", Title = "Product" };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        var product = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "test-product", Title = "Product",
            UserId = await db.Users.Select(user => user.Id).FirstAsync(ct),
        };
        db.Posts.Add(product);
        db.MetaFields.Add(price);
        await db.SavePostsWithMetaAsync([new() { Post = product, MetaField = price, Type = price.Type, Decimal = 10m }], ct);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var first = await OpenFormAsync();
        var second = await OpenFormAsync();
        first.ExpectedVersion.Should().Be(second.ExpectedVersion);
        var value = first.MetaValues.Single();
        var events = AppFixture.ServiceProvider.GetRequiredService<IEventManager>();
        var topic = events.Defaults.PostUpdate(type.TypeName);
        var updates = 0;
        void RecordUpdate(ManagerEventPayload payload) => Interlocked.Increment(ref updates);
        events.AddEventListener(topic, RecordUpdate);
        try
        {
            var missingVersion = await client.Request(_apiUrl).AllowAnyHttpStatus()
                .PutJsonAsync(first with { ExpectedVersion = null }, cancellationToken: ct);
            missingVersion.StatusCode.Should().Be(400);

            var failedWrite = await client.Request(_apiUrl).AllowAnyHttpStatus()
                .PutJsonAsync(first with
                {
                    Title = "Rolled back",
                    MetaValues = [value with { Decimal = 30m }, value with { Id = Guid.NewGuid(), Decimal = 40m }],
                }, cancellationToken: ct);
            failedWrite.StatusCode.Should().Be(400, await failedWrite.GetStringAsync());
            (await failedWrite.GetStringAsync()).Should().Contain("A single field was specified more than once.");
            var afterRollback = await OpenFormAsync();
            afterRollback.Title.Should().Be(first.Title);
            afterRollback.ExpectedVersion.Should().Be(first.ExpectedVersion);
            afterRollback.MetaValues.Single().Decimal.Should().Be(10m);
            updates.Should().Be(0);

            var saved = await client.Request(_apiUrl).PutJsonAsync(first with
            {
                MetaValues = [value with { Decimal = 25m }],
            }, cancellationToken: ct).ReceiveJson<PostDetailResponse>();
            saved.Version.Should().BeGreaterThan(first.ExpectedVersion!.Value);
            updates.Should().Be(1);

            var stale = await client.Request(_apiUrl).AllowAnyHttpStatus().PutJsonAsync(second with
            {
                MetaValues = [second.MetaValues.Single() with { Decimal = 99m }],
            }, cancellationToken: ct);
            stale.StatusCode.Should().Be(460, await stale.GetStringAsync());
            var afterConflict = await OpenFormAsync();
            afterConflict.ExpectedVersion.Should().Be(saved.Version);
            afterConflict.Title.Should().Be(first.Title);
            afterConflict.MetaValues.Single().Decimal.Should().Be(25m);
            updates.Should().Be(1);
        }
        finally
        {
            events.RemoveEventListener(topic, RecordUpdate);
        }

        async Task<UpdatePostRequest> OpenFormAsync()
        {
            var form = await client.Request(_apiUrl, "edit", product.Id)
                .GetJsonAsync<PostEditViewModel>(cancellationToken: ct);
            return _fixture.Create<UpdatePostRequest>() with
            {
                Id = form.Post.Id, ExpectedVersion = form.Post.Version, Type = form.Post.Type,
                Title = form.Post.Title, Slug = form.Post.Slug, Tags = form.Post.Tags, Status = form.Post.Status,
                Content = form.Post.Content, Excerpt = form.Post.Excerpt, LangCode = form.Post.LangCode,
                CategoryIds = form.Post.CategoryIds,
                MetaValues = form.Post.MetaValues.Select(meta => _fixture.UpdateSimpleCreateMetaValueRequest(meta.Id, meta.MetaField!.Id, EMetaFieldType.Decimal)
                    with { Decimal = meta.Decimal }).ToArray(),
            };
        }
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
