using AutoFixture;
using Bogus;
using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Utils;
using Mars.Data.Entities;
using Mars.Identity.Abstractions.Utils;
using Mars.Identity.Contracts.Users;

namespace Mars.Test.Common.FixtureCustomizes;

public static class UserFixtureCustomizeExtension
{
    public static CreateUserRequest User()
        => User(new Faker("ru"));

    public static CreateUserRequest User(Faker faker, IReadOnlyCollection<CreateMetaValueRequest>? metaValues = null)
        => new Faker<CreateUserRequest>("ru")
            .RuleFor(s => s.UserName, f => f.Person.UserName)
            .RuleFor(s => s.FirstName, f => f.Person.FirstName)
            .RuleFor(s => s.LastName, f => f.Person.LastName)
            .RuleFor(s => s.Email, (f, s) => faker.Internet.Email(s.FirstName, s.LastName))
            .RuleFor(s => s.PhoneNumber, f => f.PickRandom(PhoneUtil.NormalizePhone(f.Phone.PhoneNumber("+7 (914) ### ## ##")), null))
            .RuleFor(s => s.Password, Password.Generate(6, 2))
            .RuleFor(s => s.Roles, ["Viewer"])
            .RuleFor(s => s.BirthDate, new DateTime(1991, 6, 10))
            .RuleFor(s => s.Gender, UserGender.Male)
            .RuleFor(s => s.Type, UserTypeEntity.DefaultTypeName)
            .RuleFor(s => s.MetaValues, metaValues ?? [])
            .Generate();

    public static CreateUserRequest CreateUserWithMetaValues(this IFixture fixture, Guid metaFieldId, EMetaFieldType type)
    {
        var faker = new Faker("ru");

        var user = User(faker, [fixture.CreateSimpleCreateMetaValueRequest(metaFieldId, type)]);

        return user;
    }
}
