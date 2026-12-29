using AutoFixture;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Repositories;
using Mars.Data.Repositories.Mappings;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.EntityFrameworkCore;

namespace Mars.Integration.Tests.Controllers.Users;

internal static class UserMetadataFixture
{
    public static async Task<(UserEntity User, IReadOnlyCollection<ModifyMetaValueDetailQuery> Values)>
        CreateUserWithMetadata(this IFixture fixture, MarsDbContext db)
    {
        var ct = TestContext.Current.CancellationToken;
        var user = fixture.Create<UserEntity>();
        var fields = fixture.CreateMany<NonPostMetaFieldEntity>(3).ToArray();
        var type = await db.UserTypes.SingleAsync(type => type.TypeName == UserTypeEntity.DefaultTypeName, ct);
        user.UserTypeId = type.Id;
        foreach (var field in fields)
            field.UserTypeId = type.Id;

        var definitions = fields.ToDictionary(field => field.Id, field => field.ToDto());
        var values = fields.Select(field =>
            fixture.CreateSimpleCreateMetaValueRequest(field.Id, field.Type).ToQuery(definitions)).ToArray();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.NonPostMetaFields.AddRange(fields);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        await new UserValueStorage(db).ReplaceAsync(user.Id, type.Id, values, ct);
        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return (user, values);
    }
}
