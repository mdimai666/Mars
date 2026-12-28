using FluentAssertions;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.QueryLang.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Scenarios.QueryLang;

public class ListPostScenariosTests : ApplicationTests
{
    private readonly SetupDataHelper _setupDataHelper;
    private readonly IQueryLangLinqDatabaseQueryHandler _queryLang;

    public ListPostScenariosTests(ApplicationFixture appFixture) : base(appFixture)
    {
        _setupDataHelper = new SetupDataHelper(appFixture);
        _queryLang = AppFixture.ServiceProvider.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
    }

    [IntegrationFact]
    public async Task Scenario_PinnedPostsFilterAndSort_ReturnsMatchingPosts()
    {
        const string typeName = "pinnedPosts";
        await _setupDataHelper.SetupPostTypeAndPosts(
            typeName,
            [new() { Id = Guid.NewGuid(), Type = EMetaFieldType.Bool, Key = "pinned", Title = "Pinned" }],
            4,
            (post, i) => post.Slug = $"post-{i}",
            (_, i) => [new() { Type = EMetaFieldType.Bool, Bool = i == 1 || i == 2 }]);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var result = (IEnumerable<PostQueryModel>)(await _queryLang.Handle(
            $"{typeName}.Where(pinned == true).OrderByDescending(Slug).Take(2)", new(), default))!;

        result.Select(post => post.Slug).Should().Equal("post-2", "post-1");
    }
}
