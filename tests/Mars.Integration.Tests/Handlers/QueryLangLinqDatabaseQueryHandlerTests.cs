using System.Text.Json;
using AutoFixture;
using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Repositories;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Scenarios;
using Mars.Nodes.Abstractions;
using Mars.Nodes.Core;
using Mars.QueryLang.Host.Services;
using Mars.QueryLang.Services;
using Mars.Test.Common.Constants;
using Mars.Test.Common.FixtureCustomizes;
using Mars.WebApp.Nodes.Host.Nodes;
using Mars.WebApp.Nodes.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Mars.Integration.Tests.Handlers;

public class QueryLangLinqDatabaseQueryHandlerTests : ApplicationTests
{
    private readonly SetupDataHelper _setupDataHelper;
    private readonly IQueryLangLinqDatabaseQueryHandler _handler;

    public QueryLangLinqDatabaseQueryHandlerTests(ApplicationFixture appFixture) : base(appFixture)
    {
        _setupDataHelper = new SetupDataHelper(appFixture);
        _handler = appFixture.ServiceProvider.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
    }

    [IntegrationFact]
    public async Task Handle_LinqDatabaseQuery_Success()
    {
        // Arrange
        _ = nameof(QueryLangLinqDatabaseQueryHandler.Handle);

        var expression = "Posts.Where(post.Title==\"111\").ToList()";

        var createdPosts = _fixture.CreateMany<PostEntity>(3).ToList();
        createdPosts.ForEach(s => s.Title = "111");
        createdPosts[0].Title = "000";
        var ef = AppFixture.MarsDbContext();
        await ef.Posts.AddRangeAsync(createdPosts);
        await ef.SaveChangesAsync();
        ef.ChangeTracker.Clear();

        // Act
        var result = await _handler.Handle(expression, new(), default);

        // Assert
        result.Should().NotBeNull();
        var pgResult = (result as IEnumerable<PostQueryModel>)!;
        pgResult.Count().Should().Be(2);
    }

    [IntegrationFact]
    public async Task Handle_CmsPageAndTerminals_RunInPostgreSql()
    {
        const string typeName = "querylangPage";
        var cancellationToken = TestContext.Current.CancellationToken;
        var (type, posts) = await _setupDataHelper.SetupPostTypeAndPosts(typeName,
            [new() { Id = Guid.NewGuid(), Type = EMetaFieldType.Int, Key = "price", Title = "Price" }],
            125,
            (post, i) =>
            {
                post.Slug = $"querylang-page-{i:000}";
                post.Title = i == 124 ? "Literal (100%) and _" : "QueryLang page";
            },
            (_, i) => [new() { Type = EMetaFieldType.Int, Int = i / 2 }]);
        var services = AppFixture.ServiceProvider;
        var catalog = services.GetRequiredService<IMetaModelTypesLocator>();
        catalog.InvalidatePostTypeCatalog();

        var expected = posts.OrderByDescending(row => int.Parse(row.Slug[^3..]) / 2).ThenBy(row => row.Id)
            .Select(row => row.Id).ToArray();
        var ordered = $"{typeName}.OrderByDescending(price)";
        async Task<PostQueryModel[]> Page(string expression)
            => ((IEnumerable<PostQueryRow>)(await _handler.Handle(expression, new(), cancellationToken))!)
                .Select(row => row.Post).ToArray();

        (await Page(ordered)).Select(row => row.Id).Should().Equal(expected[..20]);
        (await Page(ordered + ".Take(100)")).Should().HaveCount(100);
        (await Page(ordered + ".Take(0)")).Should().BeEmpty();
        (await Page(ordered + ".Skip(200)")).Should().BeEmpty();
        (await Page(ordered + ".Take(10)")).Select(row => row.Id).Should().Equal(expected[..10]);
        (await Page(ordered + ".Skip(10).Take(10).ToList()")).Select(row => row.Id).Should().Equal(expected[10..20]);
        var ascending = posts.OrderBy(row => int.Parse(row.Slug[^3..]) / 2).ThenBy(row => row.Id).Take(10);
        (await Page($"{typeName}.OrderBy(price).Take(10)")).Select(row => row.Id).Should().Equal(ascending.Select(row => row.Id));
        var last = await _handler.Handle($"{typeName}.FirstOrDefault(price == 62)", new(), cancellationToken);
        last.Should().BeOfType<PostQueryRow>().Which.Post.Slug.Should().Be("querylang-page-124");
        var contains = await Page($"""{typeName}.Where(p => p.Title.Contains("(100%) and _"))""");
        contains.Should().ContainSingle().Which.Id.Should().Be(expected[0]);
        (await _handler.Handle($"{typeName}.FirstOrDefault(price > 62)", new(), cancellationToken)).Should().BeNull();
        (await _handler.Handle($"{typeName}.Count(price >= 0)", new(), cancellationToken)).Should().Be(125);
        (await _handler.Handle($"{typeName}.Any(price > 62)", new(), cancellationToken)).Should().Be(false);
        (await _handler.Handle($"{typeName}.Any(price > 60)", new(), cancellationToken)).Should().Be(true);

        // Check the page selected by PostgreSQL before the result rows and relations are assembled.
        var repository = services.GetRequiredService<CmsQueryRepository>();
        var definition = catalog.GetPostTypeById(type.Id)!;
        var request = new CmsQueryRepository.Query([new("price", ">=", 0)], "price", true, 10, 10, CmsQueryRepository.Result.List);
        await using var command = repository.BuildCommand(typeof(PostQueryModel), definition, request);
        command.Parameters[0].Value.Should().Be("""{"user_id":null,"roles":[]}""");
        command.CommandText.Should().Be("SELECT value::text FROM cms.query_content($1::jsonb, $2, $3::uuid, $4::jsonb) AS value");
        command.Parameters[1].Value.Should().Be("post");
        command.Parameters[2].Value.Should().Be(definition.Id);
        using var payload = JsonDocument.Parse((string)command.Parameters[3].Value!);
        payload.RootElement.GetProperty("filters")[0].GetProperty("field").GetString().Should().Be("price");
        payload.RootElement.GetProperty("filters")[0].GetProperty("value").GetInt32().Should().Be(0);
        payload.RootElement.GetProperty("sort").GetString().Should().Be("price");
        payload.RootElement.GetProperty("skip").GetInt32().Should().Be(10);
        payload.RootElement.GetProperty("take").GetInt32().Should().Be(10);
        var rawPage = await repository.ExecuteAsync(typeof(PostQueryModel), definition, request, cancellationToken);
        rawPage.Should().BeOfType<PostQueryModel[]>().Which.Select(row => row.Id).Should().Equal(expected[10..20]);
        var rawCount = await repository.ExecuteAsync(typeof(PostQueryModel), definition,
            request with { Result = CmsQueryRepository.Result.Count, Skip = 0 }, cancellationToken);
        rawCount.Should().Be(125);
        var rawAny = await repository.ExecuteAsync(typeof(PostQueryModel), definition,
            request with { Result = CmsQueryRepository.Result.Any, Skip = 0 }, cancellationToken);
        rawAny.Should().Be(true);
    }

    [IntegrationFact]
    public async Task Handle_OtherCmsSources_ReturnBoundedPages()
    {
        string[] sources =
        [
            "PostTypes", "PostCategories", "PostCategoryTypes", "NavMenus", "Feedbacks", "PostStatuses",
            "PostTypePresentations", "MetaFields", "NonPostMetaFields", "PostMetaValues", "PostCategoryMetaValues", "MetaSequences",
        ];
        foreach (var source in sources)
        {
            var page = (System.Collections.IEnumerable)(await _handler.Handle(
                $"{source}.Take(1)", new(), TestContext.Current.CancellationToken))!;
            page.Cast<object>().Should().HaveCountLessThanOrEqualTo(1, source);
        }
    }

    [IntegrationFact]
    public async Task Handle_UnsupportedCmsOperations_RejectsBeforeReadingRows()
    {
        string[] unsupported =
        [
            "Posts.GroupBy(Slug)", "Posts.Join(Posts)", "Union(Posts.Take(1),Posts.Take(1))",
            "Posts.Union(Posts.Take(1))", "Posts.DistinctBy(Slug)", "Posts.Select(Title)",
            "Posts.Take(1).Count()", "Posts.Skip(1).Any()", "Posts.Take(1).Where(Id == null)",
            "Posts.OrderBy(Title).OrderBy(Slug)", "Posts.Where(Title == Slug.ToLower())",
            """Posts.Where(Title == "a" && Slug == "b")""", "Posts.Where(Unknown == 1)", "Posts.ToList() junk",
        ];
        foreach (var expression in unsupported)
        {
            var action = () => _handler.Handle(expression, new(), TestContext.Current.CancellationToken);
            await action.Should().ThrowAsync<NotSupportedException>().WithMessage("*QueryLang*");
        }

        foreach (var expression in new[] { "Posts.Take(101)", "Posts.Skip(-1)", "Posts.Take(-1)" })
        {
            var action = () => _handler.Handle(expression, new(), TestContext.Current.CancellationToken);
            await action.Should().ThrowAsync<ArgumentOutOfRangeException>();
        }
    }

    [IntegrationFact]
    public async Task Handle_LinqForMetaField_Works()
    {
        // Arrange
        _ = nameof(QueryLangLinqDatabaseQueryHandler.Handle);

        var (postTypeDetail, posts) = await SetupPostType();
        var mf = postTypeDetail.MetaFields.First();

        var expression = $"{postTypeDetail.TypeName}.Where(post.str1==\"v1\").ToList()";
        var post = posts.First(post => post.Tags.Contains("v1"));

        // Act
        var metaPostsObject = await _handler.Handle(expression, new(), default);

        // Assert
        metaPostsObject.Should().NotBeNull();
        var result = metaPostsObject.Should().BeAssignableTo<IEnumerable<PostQueryRow>>().Which.Should().ContainSingle().Which;
        result.Post.Id.Should().Be(post.Id);
        result.Fields["str1"].Should().Be("v1");
    }

    [IntegrationFact]
    public async Task Handle_FirstTypedModel_AnonymousUserCannotReadFeedbackRelation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var adminScope = AppFixture.CreateCmsAdminScope();
        var services = adminScope.ServiceProvider;
        var postTypes = services.GetRequiredService<IPostTypeRepository>();
        var posts = services.GetRequiredService<IPostRepository>();
        var menus = services.GetRequiredService<INavMenuRepository>();
        var feedback = services.GetRequiredService<IFeedbackRepository>();
        var reference = _fixture.Create<MetaFieldDto>() with
        {
            Key = "linked_post", Type = MetaFieldType.Relation, ModelName = "Post.target",
            Default = null, Options = null, IsMultiple = false, IsNullable = true, Variants = [],
        };
        var menuField = reference with { Id = Guid.NewGuid(), Key = "linked_menu", ModelName = "NavMenu" };
        var feedbackField = reference with { Id = Guid.NewGuid(), Key = "linked_feedback", ModelName = "Feedback" };
        var userField = reference with { Id = Guid.NewGuid(), Key = "linked_user", ModelName = "User" };
        var nestedField = reference with { Id = Guid.NewGuid(), Key = "nested_link", ModelName = "Post" };
        await postTypes.Create(Type("target", [nestedField]), cancellationToken);
        await postTypes.Create(Type("source", [reference, menuField, feedbackField, userField]), cancellationToken);
        var nestedId = await posts.Create(Post("post", []), cancellationToken);
        var targetId = await posts.Create(Post("target",
            [ModifyMetaValueDetailQuery.GetBlank(nestedField) with { ModelId = nestedId }]), cancellationToken);
        var menuId = await menus.Create(new()
        {
            Id = null, Title = "Example menu", Slug = "relation-menu", Disabled = false, Tags = [], MenuItems = [],
            Class = "", Style = "", Roles = [], RolesInverse = false,
        }, cancellationToken);
        var createdFeedback = await feedback.Create(new()
        {
            Title = "Example feedback", Content = "", Email = null, Phone = null,
            Type = nameof(FeedbackType.InfoMessage), FilledUsername = "",
        }, cancellationToken);
        var sourceId = await posts.Create(Post("source",
        [
            ModifyMetaValueDetailQuery.GetBlank(reference) with { ModelId = targetId },
            ModifyMetaValueDetailQuery.GetBlank(menuField) with { ModelId = menuId },
            ModifyMetaValueDetailQuery.GetBlank(feedbackField) with { ModelId = createdFeedback.Id },
            ModifyMetaValueDetailQuery.GetBlank(userField) with { ModelId = UserConstants.TestUserId },
        ]), cancellationToken);
        services.GetRequiredService<IMetaModelTypesLocator>().InvalidatePostTypeCatalog();

        var source = (PostQueryRow)(await _handler.Handle("source.FirstOrDefault()", new(), cancellationToken))!;
        source.Post.Id.Should().Be(sourceId);
        var related = source.Fields["linked_post"].Should().BeOfType<PostQueryRow>().Which;
        related.Post.Id.Should().Be(targetId);
        related.Fields["nested_linkId"].Should().Be(nestedId);
        related.Fields["nested_link"].Should().BeNull();
        source.Fields["linked_menu"].Should().BeOfType<NavMenuDetail>().Which.Id.Should().Be(menuId);
        source.Fields["linked_feedbackId"].Should().BeNull();
        source.Fields["linked_feedback"].Should().BeNull();
        source.Fields["linked_user"].Should().BeOfType<PostQueryAuthor>().Which.Id.Should().Be(UserConstants.TestUserId);

        (await _handler.Handle("Feedbacks.Count()", new(), cancellationToken)).Should().Be(0);
        (await _handler.Handle("Feedbacks.Any()", new(), cancellationToken)).Should().Be(false);
        (await _handler.Handle("Feedbacks.FirstOrDefault()", new(), cancellationToken)).Should().BeNull();

        var adminHandler = services.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
        var adminSource = (PostQueryRow)(await adminHandler.Handle("source.FirstOrDefault()", new(), cancellationToken))!;
        adminSource.Fields["linked_feedbackId"].Should().Be(createdFeedback.Id);
        adminSource.Fields["linked_feedback"].Should().BeOfType<FeedbackDetail>().Which.Id.Should().Be(createdFeedback.Id);
        var result = await adminHandler.Handle("Feedbacks.FirstOrDefault()", new(), cancellationToken);
        result.Should().BeOfType<FeedbackDetail>().Which.Id.Should().Be(createdFeedback.Id);

        static CreatePostTypeQuery Type(string name, MetaFieldDto[] fields) => new()
        {
            TypeName = name, Title = name, Tags = [], PostStatusList = [], EnabledFeatures = [], Disabled = false,
            Visibility = PostTypeVisibility.Public, MetaFields = fields,
        };

        static CreatePostQuery Post(string type, ModifyMetaValueDetailQuery[] fields) => new()
        {
            Title = type, Type = type, Slug = type, Tags = [], UserId = UserConstants.TestUserId,
            Status = null, Content = null, Excerpt = null, LangCode = "", CategoryIds = [], MetaValues = fields,
        };
    }

    [IntegrationFact]
    public async Task Handle_DisabledPostType_AdminReadsFieldsWithoutPublishingTheType()
    {
        var ct = TestContext.Current.CancellationToken;
        const string typeName = "disabledproduct";
        var (type, posts) = await SetupPostType(typeName, createPostCount: 1);
        await using var db = DbContext;
        var definition = await db.PostTypes.SingleAsync(item => item.Id == type.Id, ct);
        definition.Disabled = true;
        await db.SaveChangesAsync(ct);

        using var adminScope = AppFixture.CreateCmsAdminScope();
        using var anonymousScope = AppFixture.ServiceProvider.CreateScope();
        var admin = adminScope.ServiceProvider;
        var anonymous = anonymousScope.ServiceProvider;
        var catalog = anonymous.GetRequiredService<IMetaModelTypesLocator>();
        catalog.InvalidatePostTypeCatalog();

        var adminRepository = admin.GetRequiredService<IPostTypeRepository>();
        (await adminRepository.ListAllDetail(ct)).Should().Contain(item => item.Id == type.Id && item.Disabled);
        (await adminRepository.ListPublicDetail(ct)).Should().NotContain(item => item.Id == type.Id);

        var expression = $"""{typeName}.FirstOrDefault(str1 == "v0")""";
        var row = (await admin.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>().Handle(expression, new(), ct))
            .Should().BeOfType<PostQueryRow>().Which;
        row.Post.Id.Should().Be(posts.Single().Id);
        row.Fields["str1"].Should().Be("v0");

        var node = new AppEntityReadNode { Expression = expression, ExpressionInput = NodeExpressionInput.String };
        var runtime = Substitute.For<IRuntimeNodeScope>();
        runtime.ServiceProvider.Returns(admin);
        var message = new NodeMsg();
        await new AppEntityReadNodeImpl(node, runtime, catalog).Execute(message, (_, _) => { },
            new(Guid.NewGuid(), Guid.NewGuid(), 0, ct, 0));
        message.Get<AppEntityReadRequestInfo>()!.EntityUri.ToString().Should().Be($"/Post/{typeName}");
        message.Payload.Should().BeOfType<PostQueryRow>().Which.Post.Id.Should().Be(row.Post.Id);

        (await anonymous.GetRequiredService<IPostTypeRepository>().ListAllDetail(ct)).Should().NotContain(item => item.Id == type.Id);
        catalog.PostTypesDict().Should().NotContainKey(typeName);
        var publicQuery = anonymous.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => publicQuery.Handle(expression, new(), ct));
    }

    async Task<(PostTypeDetail postTypeDetail, PostDetail[] posts)> SetupPostType(string typeName = "mytype", int createPostCount = 3)
    {
        var postType = _fixture.Create<CreatePostTypeRequest>().ToQuery() with { TypeName = typeName };
        var metaField = _fixture.Create<MetaFieldDto>() with { Key = "str1", Type = MetaFieldType.String };
        postType = postType with { MetaFields = [metaField], EnabledFeatures = [], PostStatusList = [] };
        using var adminScope = AppFixture.CreateCmsAdminScope();
        var pts = adminScope.ServiceProvider.GetRequiredService<IPostTypeRepository>();
        var ps = adminScope.ServiceProvider.GetRequiredService<IPostRepository>();
        var postTypeId = await pts.Create(postType, default);

        var posts = _fixture.CreateMany<CreatePostRequest>(createPostCount).Select((post, i) => post.ToQuery(UserConstants.TestUserId, postType.MetaFields.ToDictionary(s => s.Id)) with
        {
            Title = $"title - {i}",
            Type = postType.TypeName,
            Status = "",
            Tags = [$"v{i}"],
            MetaValues = [_fixture.Create<ModifyMetaValueDetailQuery>() with {
                MetaFieldId = metaField.Id,
                MetaField = metaField,
                StringShort = $"v{i}",
            }]
        }).ToArray();

        var postTypeDetail = (await pts.GetDetailByName(postType.TypeName, default))!;

        foreach (var post in posts) await ps.Create(post, default);

        var postList = await ps.ListAllDetail(new() { Type = postType.TypeName }, default);

        return (postTypeDetail, postList.ToArray());
    }
}
