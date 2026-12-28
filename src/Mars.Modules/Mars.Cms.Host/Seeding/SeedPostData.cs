using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Feature = Mars.Cms.Contracts.PostTypes.PostTypeConstants.Features;

namespace Mars.Cms.Host.Seeding;

public static class SeedPostData
{
    public static async Task SeedFirstData(MarsDbContext ef, IServiceProvider services)
    {
        var postTypes = services.GetRequiredService<IPostTypeRepository>();
        if ((await postTypes.List(new() { Take = 1, IncludeTotalCount = false, IncludeComponent = true }, CancellationToken.None)).Items.Count > 0)
            return;

        var statuses = PostStatusEntity.DefaultStatuses().Select(status => new PostStatusDto
        {
            Id = status.Id,
            Slug = status.Slug,
            Title = status.Title,
            Color = status.Color,
            Order = status.Order,
        }).ToArray();
        await postTypes.Create(new()
        {
            Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            Title = "Записи",
            TypeName = "post",
            Tags = [],
            Disabled = false,
            Visibility = PostTypeVisibility.Public,
            EnabledFeatures = [Feature.Content, Feature.Status, Feature.Tags],
            PostStatusList = statuses,
            MetaFields = [],
        }, CancellationToken.None);

        await SeedNavMenu(services.GetRequiredService<INavMenuRepository>());
        var userId = await ef.Users.Select(user => user.Id).FirstAsync();
        var posts = services.GetRequiredService<IPostRepository>();
        await posts.Create(new()
        {
            Title = "Hello world!",
            Slug = "helloworld",
            Type = "post",
            Content = "<p> hello on Mars!</p>",
            UserId = userId,
            Status = statuses[0].Slug,
            Tags = [],
            Excerpt = null,
            LangCode = "",
            CategoryIds = [],
            MetaValues = [],
        }, CancellationToken.None);
    }

    static async Task SeedNavMenu(INavMenuRepository repository)
    {
        if ((await repository.List(new() { Take = 1, IncludeTotalCount = false }, CancellationToken.None)).Items.Count > 0)
            return;

        await repository.Create(new CreateNavMenuQuery
        {
            Id = null,
            Title = "Главное меню",
            Slug = "top",
            Disabled = false,
            Tags = [],
            Class = "",
            Style = "",
            Roles = [],
            RolesInverse = false,
            MenuItems = [SeedMenuItem("Главная", "/"), SeedMenuItem("Контакты", "/contacts")],
        }, CancellationToken.None);
    }

    static NavMenuItemDto SeedMenuItem(string title, string url) => new()
    {
        Id = Guid.NewGuid(),
        ParentId = Guid.Empty,
        Title = title,
        Url = url,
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
