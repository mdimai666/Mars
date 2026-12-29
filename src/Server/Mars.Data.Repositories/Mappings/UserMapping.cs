using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Data.Entities;
using Mars.Data.OwnedTypes.Users;
using Mars.Identity.Abstractions.Dto.Profile;
using Mars.Identity.Abstractions.Dto.SSO;
using Mars.Identity.Abstractions.Dto.Users;
using Microsoft.AspNetCore.Identity;

namespace Mars.Data.Repositories.Mappings;

internal static class UserMapping
{
    public static UserSummary ToSummary(this UserEntity entity)
        => new()
        {
            Id = entity.Id,
            FirstName = entity.FirstName,
            LastName = entity.LastName,
            MiddleName = entity.MiddleName,
            AvatarUrl = entity.AvatarUrl
        };

    public static UserDetail ToDetail(this UserEntity entity, IReadOnlyList<MetaValueDetailDto> values)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            ModifiedAt = entity.ModifiedAt,
            FirstName = entity.FirstName,
            LastName = entity.LastName,
            MiddleName = entity.MiddleName,
            Email = entity.Email,
            PhoneNumber = entity.PhoneNumber,
            UserName = entity.UserName ?? "xxxx",
            BirthDate = entity.BirthDate,
            Gender = entity.Gender.ToMap(),
            Roles = entity.Roles!.Select(s => s.Name).ToArray()!,
            AvatarUrl = entity.AvatarUrl,
            About = entity.About,

            Type = entity.UserType.TypeName,
            MetaValues = ToDetailDictionary(values),
        };

    public static UserEditDetail ToEditDetail(this UserEntity entity, IReadOnlyList<MetaValueDetailDto> values)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            ModifiedAt = entity.ModifiedAt,
            FirstName = entity.FirstName,
            LastName = entity.LastName,
            MiddleName = entity.MiddleName,
            Email = entity.Email,
            PhoneNumber = entity.PhoneNumber,
            UserName = entity.UserName ?? "xxxx",
            BirthDate = entity.BirthDate,
            Gender = entity.Gender.ToMap(),
            Roles = entity.Roles!.Select(s => s.Name).ToArray()!,
            AvatarUrl = entity.AvatarUrl,
            About = entity.About,

            Type = entity.UserType.TypeName,
            MetaValues = values,
            UserTypeDetail = entity.UserType.ToDetail(),
        };

    public static IReadOnlyCollection<UserSummary> ToSummaryList(this IEnumerable<UserEntity> entities)
        => entities.Select(ToSummary).ToList();

    private static IReadOnlyDictionary<string, MetaValueDetailDto> ToDetailDictionary(IReadOnlyList<MetaValueDetailDto> values)
        => values.GroupBy(value => value.MetaField.Key)
            .ToDictionary(group => group.Key, group => group.OrderBy(value => value.Index).ThenBy(value => value.Id).First());

    public static UserProfileDto ToProfile(this UserEntity entity, IReadOnlyList<MetaValueDetailDto> values)
        => new()
        {
            Id = entity.Id,
            CreatedAt = entity.CreatedAt,
            ModifiedAt = entity.ModifiedAt,
            FirstName = entity.FirstName,
            LastName = entity.LastName,
            MiddleName = entity.MiddleName,
            Email = entity.Email,
            PhoneNumber = entity.PhoneNumber,
            UserName = entity.UserName ?? "xxxx",
            BirthDate = entity.BirthDate,
            Gender = entity.Gender.ToMap(),
            Roles = entity.Roles!.Select(s => s.Name).ToArray()!,
            Type = entity.UserType.TypeName,
            MetaValues = ToDetailDictionary(values),

            AvatarUrl = entity.AvatarUrl,
            About = entity.About,
        };

    public static Mars.Identity.Contracts.Users.UserGender ToMap(this Mars.Data.OwnedTypes.Users.UserGender gender)
        => (Mars.Identity.Contracts.Users.UserGender)gender;
    public static Mars.Data.OwnedTypes.Users.UserGender ToMap(this Mars.Identity.Contracts.Users.UserGender gender)
        => (Mars.Data.OwnedTypes.Users.UserGender)gender;

    /// <summary>Local-part почты — username-fallback: полное письмо не проходит валидацию username ('@' запрещён).</summary>
    public static string? EmailLocalPart(string? email)
        => email?.Split('@', 2)[0];

    public static UserEntity ToEntity(this CreateUserQuery query, Guid userTypeId, ILookupNormalizer lookupNormalizer)
        => new()
        {
            Id = query.Id ?? Guid.Empty,
            UserName = query.UserName ?? EmailLocalPart(query.Email),
            NormalizedUserName = lookupNormalizer.NormalizeName(query.UserName ?? EmailLocalPart(query.Email)),

            Email = query.Email,
            NormalizedEmail = lookupNormalizer.NormalizeEmail(query.Email),

            FirstName = query.FirstName,
            LastName = query.LastName ?? "",

            EmailConfirmed = true,
            LockoutEnabled = true,

            PhoneNumber = query.PhoneNumber,
            BirthDate = query.BirthDate,
            Gender = ParseGender(query.Gender),
            AvatarUrl = query.AvatarUrl,
            About = query.About,

            UserTypeId = userTypeId,
        };

    public static UserEntity UpdateEntity(this UserEntity entity, UpdateUserQuery query, ILookupNormalizer lookupNormalizer)
    {
        entity.UserName = query.UserName;
        entity.NormalizedUserName = lookupNormalizer.NormalizeName(entity.UserName);
        entity.FirstName = query.FirstName;
        entity.LastName = query.LastName ?? "";
        entity.MiddleName = query.MiddleName;
        entity.Email = query.Email;

        entity.PhoneNumber = query.PhoneNumber;
        entity.BirthDate = query.BirthDate;
        entity.Gender = UserMapping.ParseGender(query.Gender);
        entity.AvatarUrl = query.AvatarUrl;
        entity.About = query.About;

        entity.ModifiedAt = DateTimeOffset.Now;
        return entity;
    }

    public static UserGender ParseGender(Mars.Identity.Contracts.Users.UserGender gender)
        => gender switch
        {
            Mars.Identity.Contracts.Users.UserGender.None => UserGender.None,
            Mars.Identity.Contracts.Users.UserGender.Male => UserGender.Male,
            Mars.Identity.Contracts.Users.UserGender.Female => UserGender.Female,
            _ => throw new NotImplementedException(),
        };

    public static AuthorizedUserInformationDto ToDto(this UserEntity entity)
        => new()
        {
            Id = entity.Id,
            FirstName = entity.FirstName,
            LastName = entity.LastName,
            MiddleName = entity.MiddleName,
            PhoneNumber = entity.PhoneNumber,
            Email = entity.Email,
            UserName = entity.UserName!,
            BirthDate = entity.BirthDate,
            Gender = entity.Gender.ToMap(),
            Roles = entity.Roles!.Select(s => s.Name).ToArray()!,
            SecurityStamp = entity.SecurityStamp!,
            AvatarUrl = entity.AvatarUrl
        };

    public static UserEntity ToEntity(this UpsertUserRemoteDataQuery query, Guid userTypeId, ILookupNormalizer lookupNormalizer)
        => new()
        {
            //Id = query.Id ?? Guid.Empty,
            UserName = query.PreferredUserName ?? EmailLocalPart(query.Email),
            NormalizedUserName = lookupNormalizer.NormalizeName(query.PreferredUserName ?? EmailLocalPart(query.Email)),

            Email = query.Email,
            NormalizedEmail = lookupNormalizer.NormalizeEmail(query.Email),

            FirstName = query.FirstName,
            LastName = query.LastName ?? "",
            MiddleName = query.MiddleName,

            EmailConfirmed = true,
            LockoutEnabled = true,

            PhoneNumber = query.PhoneNumber,
            BirthDate = query.BirthDate,
            Gender = ParseGender(query.Gender),
            UserTypeId = userTypeId,
            AvatarUrl = query.AvatarUrl,
        };

    public static UserEntity UpdateEntity(this UserEntity entity, UpsertUserRemoteDataQuery query)
    {
        entity.FirstName = query.FirstName;
        entity.LastName = query.LastName ?? "";
        entity.MiddleName = query.MiddleName;
        entity.Email = query.Email;

        entity.PhoneNumber = query.PhoneNumber;
        entity.BirthDate = query.BirthDate;
        entity.Gender = UserMapping.ParseGender(query.Gender);

        entity.ModifiedAt = DateTimeOffset.Now;
        entity.AvatarUrl = query.AvatarUrl;
        return entity;
    }

    public static bool UserInfoHasChanges(this UserEntity entity, UpsertUserRemoteDataQuery query, string[] setupRoles)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(query);

        bool rolesEqual = entity.Roles!.Select(s => s.Name).OrderBy(x => x).SequenceEqual(setupRoles.OrderBy(x => x), StringComparer.OrdinalIgnoreCase);

        return
            entity.FirstName != query.FirstName ||
            entity.LastName != (query.LastName ?? "") ||
            entity.MiddleName != query.MiddleName ||
            entity.Email != query.Email ||
            entity.PhoneNumber != query.PhoneNumber ||
            entity.BirthDate != query.BirthDate ||
            entity.AvatarUrl != query.AvatarUrl ||
            !rolesEqual ||
            entity.Gender != UserMapping.ParseGender(query.Gender);
    }
}
