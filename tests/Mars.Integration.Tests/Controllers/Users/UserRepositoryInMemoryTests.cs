using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Infrastructure;
using Mars.Data.Repositories.Mappings;
using Mars.Identity.Abstractions.Dto.Users;
using Mars.Identity.Abstractions.Repositories;
using Mars.Identity.Abstractions.Services;
using Mars.Identity.Host.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.Users;

public sealed class UserRepositoryInMemoryTests
{
    [Fact]
    public async Task CreateUser_InMemory_RejectsMetadataBeforeWritingIdentityAndSupportsBasicUser()
    {
        var ct = TestContext.Current.CancellationToken;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:DefaultConnection"] = $"InMemoryDb:{Guid.NewGuid()}" }).Build();
        var services = new ServiceCollection().AddLogging().AddMemoryCache()
            .AddSingleton<ISecurityStampCache, SecurityStampCache>().AddMarsDataInfrastructure(configuration);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MarsDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var type = new UserTypeEntity { TypeName = "default", Title = "Default" };
        var field = new NonPostMetaFieldEntity { UserType = type, Key = "title", Title = "Title" };
        db.NonPostMetaFields.Add(field);
        db.Roles.Add(new RoleEntity { Name = "Viewer", NormalizedName = "VIEWER" });
        await db.SaveChangesAsync(ct);

        var query = new CreateUserQuery
        {
            UserName = "inmemoryuser", Email = "inmemoryuser@example.com",
            FirstName = "First", LastName = "Last", AvatarUrl = null, About = null,
            Password = "TestPassword123!", Type = type.TypeName, Roles = ["Viewer"], MetaValues = [],
        };

        await Assert.ThrowsAsync<UserActionException>(() => repository.Create(query with
        {
            MetaValues = [ModifyMetaValueDetailQuery.GetBlank(field.ToDto())],
        }, ct));
        (await db.Users.AnyAsync(ct)).Should().BeFalse();

        var id = await repository.Create(query, ct);
        var created = (await repository.GetDetail(id, ct))!;
        created.Roles.Should().BeEquivalentTo(["Viewer"]);
        created.MetaValues.Should().BeEmpty();
    }
}
