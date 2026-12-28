using FluentAssertions;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Data.Repositories;
using Mars.Data.Repositories.Helpers;
using Mars.Identity.Abstractions.Interfaces;
using Npgsql;
using NSubstitute;

namespace Mars.Integration.Tests.PostgreSql;

public class NavMenuRepositoryTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task ListAllActiveDetail_DisabledMenusAndItems_ReturnsEnabledItemsInOrder()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = fixture.CreateApplicationConnection();
        await using var source = NpgsqlDataSource.Create(connection.ConnectionString);
        var context = new CmsUserContext(Substitute.For<IRequestContext>());
        context.SetTrustedActor(fixture.AuthorId, ["Admin"]);
        using var repository = new NavMenuRepository(source, context);
        var parent = Item("Parent", Guid.Empty);
        var disabled = Item("Hidden", parent.Id) with { Disabled = true };
        var child = Item("Child", parent.Id);
        var query = new CreateNavMenuQuery
        {
            Id = null,
            Title = "Primary",
            Slug = "main",
            Disabled = false,
            Tags = [],
            MenuItems = [parent, disabled, child],
            Class = "",
            Style = "",
            Roles = ["Visitor"],
            RolesInverse = true,
        };
        var activeId = await repository.Create(query, cancellationToken);
        var disabledId = await repository.Create(query with { Title = "Secondary", Slug = "main-off", Disabled = true }, cancellationToken);

        var active = await repository.ListAllActiveDetail(new() { Ids = [activeId, disabledId] }, cancellationToken);
        var menu = active.Should().ContainSingle().Subject;
        menu.Id.Should().Be(activeId);
        menu.MenuItems.Should().BeEquivalentTo(new[] { parent, child }, options => options.WithStrictOrdering());
        menu.Roles.Should().Equal("Visitor");
        menu.RolesInverse.Should().BeTrue();
        (await repository.GetDetail(activeId, cancellationToken))!.MenuItems.Select(item => item.Id)
            .Should().Equal(parent.Id, disabled.Id, child.Id);
        (await repository.ListAll(new() { Ids = [] }, cancellationToken)).Should().BeEmpty();

        var page = await repository.ListTable(new() { Search = "MAIN", Sort = "-Title", Take = 1 }, cancellationToken);
        page.TotalCount.Should().Be(2);
        page.HasMoreData.Should().BeTrue();
        page.Items.Should().ContainSingle().Which.Id.Should().Be(disabledId);
    }

    private static NavMenuItemDto Item(string title, Guid parentId) => new()
    {
        Id = Guid.NewGuid(),
        ParentId = parentId,
        Title = title,
        Url = "/",
        Icon = null,
        Roles = [],
        RolesInverse = false,
        Class = "",
        Style = "",
        OpenInNewTab = false,
        Disabled = false,
        IsHeader = false,
        IsDivider = false,
    };
}
