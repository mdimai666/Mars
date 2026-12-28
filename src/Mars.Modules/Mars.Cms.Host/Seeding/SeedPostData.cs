using System.Text.Json.Nodes;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Repositories;
using Mars.Core.Extensions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Feature = Mars.Cms.Contracts.PostTypes.PostTypeConstants.Features;

namespace Mars.Cms.Host.Seeding;

public static class SeedPostData
{
    public static async Task SeedFirstData(
        MarsDbContext ef,
        IServiceProvider serviceProvider,
        IConfiguration configuration)
    {
        if (ef.PostTypes.Count() > 0) return;

        await SeedPostType(ef);
        await SeedNavMenu(serviceProvider.GetRequiredService<INavMenuRepository>());
        await SeedPosts(ef);
    }

    static async Task SeedPostType(MarsDbContext ef)
    {
        int count = ef.PostTypes.Count();
        if (count > 0) return;

        List<PostTypeEntity> list =
        [
            new PostTypeEntity
            {
                Id = Guid.Parse("00000000-0000-0000-0000-000000000001"),
                Title = "Записи",
                TypeName = "post",
                Statuses = PostStatusEntity.DefaultStatuses(),
                EnabledFeatures = [Feature.Content, Feature.Status, Feature.Tags],
            },
        ];

        await ef.PostTypes.AddRangeAsync(list);
        await ef.SaveChangesAsync();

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

    static async Task SeedPosts(MarsDbContext ef)
    {
        int count = ef.Posts.Count();
        if (count > 0) return;

        List<PostEntity> list = [];

        UserEntity user = ef.Users.First();

        var postTypesDict = await ef.PostTypes.ToDictionaryAsync(s => s.TypeName);
        var postTypesDictId = await ef.PostTypes.ToDictionaryAsync(s => s.Id);

        //hello post
        list.Add(new PostEntity
        {
            Id = Guid.NewGuid(),
            Title = "Hello world!",
            Slug = "helloworld",
            //Type = "post",
            PostTypeId = postTypesDict["post"].Id,
            Content = "<p> hello on Mars!</p>"
        });

        var statuses = await ef.PostStatuses.ToListAsync();
        var firstStatusByType = statuses.GroupBy(s => s.PostTypeId)
                                        .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Order).First().Id);

        foreach (var post in list)
        {
            post.UserId = user.Id;
            if (postTypesDictId[post.PostTypeId].EnabledFeatures.Contains(Feature.Status)
                && firstStatusByType.TryGetValue(post.PostTypeId, out var statusId))
                post.StatusId = statusId;
        }

        ef.Posts.AddRange(list);

        ef.SaveChanges();
    }
}
