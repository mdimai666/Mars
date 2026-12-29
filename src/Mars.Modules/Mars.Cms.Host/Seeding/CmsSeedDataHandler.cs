using Mars.Cms.Abstractions.Repositories;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Seeding;
using Mars.Data.Repositories.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Cms.Host.Seeding;

public class CmsSeedDataHandler : ISeedDataHandler
{
    public int Order => 10;

    public async Task SeedAsync(MarsDbContext dbContext, IServiceProvider services, IConfiguration configuration)
    {
        SeedRoles.SeedFirstData(dbContext);

        var userManager = services.GetRequiredService<UserManager<UserEntity>>();
        await SeedUsers.SeedFirstDataAsync(userManager, dbContext, configuration);

        var admin = (await userManager.GetUsersInRoleAsync("Admin")).MinBy(user => user.Id)
            ?? throw new InvalidOperationException("CMS setup requires an administrator. Check Setup credentials and password rules.");
        await using var cmsScope = services.CreateAsyncScope();
        var cmsServices = cmsScope.ServiceProvider;
        cmsServices.GetRequiredService<CmsUserContext>().SetTrustedActor(admin.Id, ["Admin"]);
        await SeedPostData.SeedFirstData(cmsServices);
        await SeedPostCategories.SeedFirstData(cmsServices.GetRequiredService<IPostCategoryTypeRepository>());
    }
}
