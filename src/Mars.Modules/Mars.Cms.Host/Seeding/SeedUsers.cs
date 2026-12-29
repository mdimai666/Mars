using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Mars.Cms.Host.Seeding;

public static class SeedUsers
{
    public static void SeedFirstData(UserManager<UserEntity> userManager, MarsDbContext ef, IConfiguration? configuration = null)
        => SeedFirstDataAsync(userManager, ef, configuration).GetAwaiter().GetResult();

    public static async Task SeedFirstDataAsync(UserManager<UserEntity> userManager, MarsDbContext ef, IConfiguration? configuration = null)
    {
        if (!await ef.UserTypes.AnyAsync())
        {
            var userType = new UserTypeEntity
            {
                Title = UserTypeEntity.DefaultTypeName,
                TypeName = UserTypeEntity.DefaultTypeName,
                Tags = [],
            };

            ef.UserTypes.Add(userType);
            await ef.SaveChangesAsync();
        }

        var adminEmail = configuration?.GetSection("Setup")["AdminEmail"] ?? "admin@mail.ru";
        var adminPassword = configuration?.GetSection("Setup")["AdminPassword"] ?? "Admin123!";
        var adminFirstName = configuration?.GetSection("Setup")["AdminFirstName"] ?? "Admin";

        if (!await ef.Users.AnyAsync())
        {
            var userType = await ef.UserTypes.AsNoTracking().FirstOrDefaultAsync(type => type.TypeName == UserTypeEntity.DefaultTypeName)
                ?? await ef.UserTypes.AsNoTracking().FirstAsync();

            // username — local-part почты: полное письмо не проходит UserNameRuleValidator (@ запрещён)
            var adminUserName = adminEmail.Split('@', 2)[0];
            if (string.IsNullOrWhiteSpace(adminUserName)) adminUserName = "admin";

            var user = new UserEntity
            {
                //Basic
                UserName = adminUserName,
                NormalizedUserName = adminUserName.ToUpper(),
                Email = adminEmail,
                NormalizedEmail = adminEmail.ToUpper(),
                EmailConfirmed = true,
                LockoutEnabled = true,

                //User
                FirstName = adminFirstName,
                LastName = "Adminov",

                UserTypeId = userType.Id,
            };

            await using var transaction = ef.Database.IsRelational() ? await ef.Database.BeginTransactionAsync() : null;
            EnsureSucceeded(await userManager.CreateAsync(user, adminPassword));
            EnsureSucceeded(await userManager.AddToRoleAsync(user, "Admin"));
            if (transaction is not null)
                await transaction.CommitAsync();
        }
    }

    private static void EnsureSucceeded(IdentityResult result)
    {
        if (!result.Succeeded)
            throw new InvalidOperationException($"Could not seed the administrator. {string.Join(" ", result.Errors.Select(error => error.Description))}");
    }
}
