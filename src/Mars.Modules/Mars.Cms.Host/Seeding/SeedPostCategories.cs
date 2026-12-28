using Mars.Cms.Abstractions.Repositories;

namespace Mars.Cms.Host.Seeding;

public static class SeedPostCategories
{
    public static async Task SeedFirstData(IPostCategoryTypeRepository repository)
    {
        if ((await repository.List(new() { Take = 1, IncludeTotalCount = false }, CancellationToken.None)).Items.Count > 0)
            return;

        await repository.Create(new()
        {
            Title = "default",
            TypeName = "default",
            Tags = ["default"],
            MetaFields = [],
        }, CancellationToken.None);
    }
}
