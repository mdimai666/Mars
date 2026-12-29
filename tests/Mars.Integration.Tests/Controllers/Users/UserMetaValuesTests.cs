using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.Posts;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Identity.Abstractions.Repositories;
using Mars.Identity.Abstractions.Services;
using Mars.Identity.Contracts.Auth;
using Mars.Identity.Contracts.Users;
using Mars.Identity.Contracts.Users.UserProfiles;
using Mars.Identity.Contracts.UserTypes;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Extensions;
using Mars.Test.Common.FixtureCustomizes;
using Mars.Test.Common.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Controllers.Users;

public sealed class UserMetaValuesTests(ApplicationFixture appFixture) : ApplicationTests(appFixture)
{
    const string _apiUrl = "/api/User";

    [IntegrationFact]
    public async Task Login_SeededAdministrator_CanReadAdministrativeDetailsAndSeededPost()
    {
        var email = AppFixture.Configuration["Setup:AdminEmail"] ?? "admin@mail.ru";
        var password = AppFixture.Configuration["Setup:AdminPassword"] ?? "Admin123!";
        using var client = await Login(email, password);
        var profile = await client.Request("/api/Account/Profile/EditModel").GetJsonAsync<UserProfileEditViewModel>();
        profile.User.Email.Should().Be(email);
        profile.User.Roles.Should().ContainSingle().Which.Should().Be("Admin");
        profile.User.MetaValues.Should().BeEmpty();

        var detail = await client.Request(_apiUrl, profile.User.Id).GetJsonAsync<UserDetailResponse>();
        detail.Id.Should().Be(profile.User.Id);
        var post = await client.Request("/api/Post/by-type/post/item/helloworld").GetJsonAsync<PostDetailResponse>();
        post.Author.Id.Should().Be(profile.User.Id);
    }

    [IntegrationFact]
    public async Task UpdateProfile_ViewerWithMetadata_CanEditOwnValuesAndCannotManageOtherUsers()
    {
        using var admin = AppFixture.GetClient();
        var field = NewField("nickname");
        var type = await CreateType(admin, field);
        var value = _fixture.CreateSimpleCreateMetaValueRequest(field.Id, EMetaFieldType.String) with { StringShort = "viewer" };
        var other = await CreateUser(admin, type, value with { Id = Guid.NewGuid(), StringShort = "other" });
        var request = NewUser(type, value) with { Roles = ["Viewer"], Password = UserConstants.TestUserPassword };
        var viewer = await admin.Request(_apiUrl).PostJsonAsync(request).CatchUserActionError().ReceiveJson<UserDetailResponse>();

        using var client = await Login(viewer.UserName, request.Password);
        var profile = await client.Request("/api/Account/Profile/EditModel").GetJsonAsync<UserProfileEditViewModel>();
        profile.User.Id.Should().Be(viewer.Id);
        profile.User.MetaValues.Should().ContainSingle().Which.StringShort.Should().Be("viewer");
        profile.User.Roles.Should().ContainSingle().Which.Should().Be("Viewer");

        var update = _fixture.UpdateSimpleCreateMetaValueRequest(value.Id, field.Id, EMetaFieldType.String)
            with { StringShort = "updated viewer" };
        var updated = await client.Request("/api/Account/Profile").PutJsonAsync(new UpdateUserProfileRequest
        {
            FirstName = viewer.FirstName,
            LastName = viewer.LastName,
            MiddleName = viewer.MiddleName,
            PhoneNumber = viewer.PhoneNumber,
            BirthDate = viewer.BirthDate,
            Gender = viewer.Gender,
            AvatarUrl = viewer.AvatarUrl,
            About = viewer.About,
            MetaValues = [update],
        }).CatchUserActionError().ReceiveJson<UserDetailResponse>();
        updated.MetaValues[field.Key].Id.Should().Be(value.Id);

        (await client.Request(_apiUrl, "edit", other.Id).AllowAnyHttpStatus().GetAsync()).StatusCode
            .Should().Be(StatusCodes.Status403Forbidden);
        (await client.Request(_apiUrl, "list/detail/offset").AllowAnyHttpStatus().GetAsync()).StatusCode
            .Should().Be(StatusCodes.Status403Forbidden);
        (await client.Request(_apiUrl).AllowAnyHttpStatus().PutJsonAsync(UpdateRequest(other))).StatusCode
            .Should().Be(StatusCodes.Status403Forbidden);
        (await client.Request(_apiUrl, other.Id).AllowAnyHttpStatus().DeleteAsync()).StatusCode
            .Should().Be(StatusCodes.Status403Forbidden);
        (await client.Request("/api/UserType", "edit", profile.UserType.Id).AllowAnyHttpStatus().GetAsync()).StatusCode
            .Should().Be(StatusCodes.Status403Forbidden);

        var otherEdit = await admin.Request(_apiUrl, "edit", other.Id).GetJsonAsync<UserEditViewModel>();
        otherEdit.User.MetaValues.Should().ContainSingle().Which.StringShort.Should().Be("other");
        var viewerEdit = await admin.Request(_apiUrl, "edit", viewer.Id).GetJsonAsync<UserEditViewModel>();
        viewerEdit.User.MetaValues.Should().ContainSingle().Which.StringShort.Should().Be("updated viewer");
    }

    [IntegrationFact]
    public async Task GetEditModel_UsersOfSameType_ReturnsOwnValuesAndDefaults()
    {
        var client = AppFixture.GetClient();
        var nickname = NewField("nickname");
        var points = NewField("points", MetaFieldType.Int);
        var active = NewField("active", MetaFieldType.Bool);
        var description = NewField("description") with { Default = new() { StringShort = "fallback" } };
        var type = await CreateType(client, nickname, points, active, description);

        var firstNickname = _fixture.CreateSimpleCreateMetaValueRequest(nickname.Id, EMetaFieldType.String) with { StringShort = "" };
        var secondNickname = _fixture.CreateSimpleCreateMetaValueRequest(nickname.Id, EMetaFieldType.String) with { StringShort = "second" };
        var first = await CreateUser(client, type, firstNickname,
            _fixture.CreateSimpleCreateMetaValueRequest(points.Id, EMetaFieldType.Int) with { Int = 0 },
            _fixture.CreateSimpleCreateMetaValueRequest(active.Id, EMetaFieldType.Bool) with { Bool = false });
        var second = await CreateUser(client, type, secondNickname,
            _fixture.CreateSimpleCreateMetaValueRequest(points.Id, EMetaFieldType.Int) with { Int = 10 },
            _fixture.CreateSimpleCreateMetaValueRequest(active.Id, EMetaFieldType.Bool) with { Bool = true },
            _fixture.CreateSimpleCreateMetaValueRequest(description.Id, EMetaFieldType.String) with { StringShort = null });

        var firstEdit = await client.Request(_apiUrl, "edit", first.Id).GetJsonAsync<UserEditViewModel>();
        var secondEdit = await client.Request(_apiUrl, "edit", second.Id).GetJsonAsync<UserEditViewModel>();
        firstEdit.Form!.Items.Select(v => v.Key).Should().BeEquivalentTo([nickname.Key, points.Key, active.Key, description.Key]);
        secondEdit.Form!.Items.Select(v => v.Key).Should().BeEquivalentTo([nickname.Key, points.Key, active.Key, description.Key]);

        var firstValues = firstEdit.User.MetaValues.ToDictionary(v => v.MetaField!.Id);
        var secondValues = secondEdit.User.MetaValues.ToDictionary(v => v.MetaField!.Id);
        firstValues[nickname.Id].StringShort.Should().BeEmpty();
        firstValues[nickname.Id].Id.Should().Be(firstNickname.Id);
        firstValues[points.Id].Int.Should().Be(0);
        firstValues[active.Id].Bool.Should().BeFalse();
        firstValues[description.Id].StringShort.Should().Be("fallback");

        secondValues[nickname.Id].StringShort.Should().Be("second");
        secondValues[nickname.Id].Id.Should().Be(secondNickname.Id);
        secondValues[points.Id].Int.Should().Be(10);
        secondValues[active.Id].Bool.Should().BeTrue();
        secondValues[description.Id].StringShort.Should().BeNull();

        var list = await client.Request(_apiUrl, "list/detail/offset").SetQueryParam("search", type)
                               .GetJsonAsync<ListDataResult<UserDetailResponse>>();
        var users = list.Items.ToDictionary(u => u.Id);
        users.Keys.Should().BeEquivalentTo([first.Id, second.Id]);
        users[first.Id].MetaValues.Keys.Should().BeEquivalentTo([nickname.Key, points.Key, active.Key]);
        users[first.Id].MetaValues[nickname.Key].Id.Should().Be(firstNickname.Id);
        users[second.Id].MetaValues.Keys.Should().BeEquivalentTo([nickname.Key, points.Key, active.Key, description.Key]);
        users[second.Id].MetaValues[nickname.Key].Id.Should().Be(secondNickname.Id);
    }

    [IntegrationFact]
    public async Task UpdateUser_FullThenPartialMetaValues_ReplacesValuesAndPersistsChanges()
    {
        var client = AppFixture.GetClient();
        var nickname = NewField("nickname");
        var description = NewField("description") with { Default = new() { StringShort = "fallback" } };
        var type = await CreateType(client, nickname, description);
        var nicknameValue = _fixture.CreateSimpleCreateMetaValueRequest(nickname.Id, EMetaFieldType.String) with { StringShort = "original" };
        var descriptionValue = _fixture.CreateSimpleCreateMetaValueRequest(description.Id, EMetaFieldType.String) with { StringShort = "description" };
        var user = await CreateUser(client, type, nicknameValue, descriptionValue);
        var other = await CreateUser(client, type,
            nicknameValue with { Id = Guid.NewGuid(), StringShort = "other" },
            descriptionValue with { Id = Guid.NewGuid(), StringShort = "other description" });

        var nicknameUpdate = _fixture.UpdateSimpleCreateMetaValueRequest(nicknameValue.Id, nickname.Id, EMetaFieldType.String)
            with { StringShort = "updated" };
        var descriptionUpdate = _fixture.UpdateSimpleCreateMetaValueRequest(Guid.NewGuid(), description.Id, EMetaFieldType.String)
            with { StringShort = "updated description" };
        var fullUpdate = await client.Request(_apiUrl).PutJsonAsync(UpdateRequest(user, nicknameUpdate, descriptionUpdate))
                                     .CatchUserActionError().ReceiveJson<UserDetailResponse>();
        fullUpdate.MetaValues[nickname.Key].Id.Should().Be(nicknameValue.Id);
        fullUpdate.MetaValues[description.Key].Id.Should().Be(descriptionUpdate.Id);

        var fullEdit = await client.Request(_apiUrl, "edit", user.Id).GetJsonAsync<UserEditViewModel>();
        fullEdit.User.MetaValues.Select(v => v.StringShort).Should().BeEquivalentTo(["updated", "updated description"]);

        var partialUpdate = await client.Request(_apiUrl).PutJsonAsync(UpdateRequest(user, nicknameUpdate with { StringShort = "partial" }))
                                        .CatchUserActionError().ReceiveJson<UserDetailResponse>();
        partialUpdate.MetaValues.Keys.Should().ContainSingle().Which.Should().Be(nickname.Key);

        using var scope = AppFixture.ServiceProvider.CreateScope();
        var userService = scope.ServiceProvider.GetRequiredService<IUserService>();
        var reread = await userService.GetDetail(user.Id, default);
        reread!.MetaValues.Keys.Should().ContainSingle().Which.Should().Be(nickname.Key);
        reread.MetaValues[nickname.Key].Id.Should().Be(nicknameValue.Id);
        reread.MetaValues[nickname.Key].StringShort.Should().Be("partial");
        var otherUser = await userService.GetDetail(other.Id, default);
        otherUser!.MetaValues[description.Key].StringShort.Should().Be("other description");
        otherUser.MetaValues[nickname.Key].StringShort.Should().Be("other");

        var partialEdit = await client.Request(_apiUrl, "edit", user.Id).GetJsonAsync<UserEditViewModel>();
        partialEdit.User.MetaValues.Single(v => v.MetaField!.Id == description.Id).StringShort.Should().Be("fallback");
    }

    [IntegrationFact]
    public async Task UpdateUser_UniqueMetaValue_AllowsOwnValueAndRejectsOtherUsersValue()
    {
        var client = AppFixture.GetClient();
        var code = NewField("code") with
        {
            Options = new JsonObject
            {
                ["validators"] = new JsonArray(new JsonObject
                {
                    ["type"] = MetaFieldValidatorCatalog.Unique,
                    ["params"] = new JsonObject(),
                }),
            },
        };
        var type = await CreateType(client, code);
        var firstValue = _fixture.CreateSimpleCreateMetaValueRequest(code.Id, EMetaFieldType.String) with { StringShort = "first" };
        var secondValue = firstValue with { Id = Guid.NewGuid(), StringShort = "second" };
        var first = await CreateUser(client, type, firstValue);
        await CreateUser(client, type, secondValue);

        var duplicate = await client.Request(_apiUrl).PostJsonAsync(NewUser(type, firstValue with { Id = Guid.NewGuid() }))
                                    .ReceiveValidationError();
        duplicate.Status.Should().Be(StatusCodes.Status400BadRequest);
        duplicate.Errors.Should().ContainKey(nameof(CreateUserRequest.MetaValues));

        var update = _fixture.UpdateSimpleCreateMetaValueRequest(firstValue.Id, code.Id, EMetaFieldType.String)
            with { StringShort = firstValue.StringShort };
        var same = await client.Request(_apiUrl).PutJsonAsync(UpdateRequest(first, update)).CatchUserActionError();
        same.StatusCode.Should().Be(StatusCodes.Status200OK);

        var occupied = await client.Request(_apiUrl).PutJsonAsync(UpdateRequest(first, update with { StringShort = secondValue.StringShort }))
                                   .ReceiveValidationError();
        occupied.Status.Should().Be(StatusCodes.Status400BadRequest);
        occupied.Errors.Should().ContainKey(nameof(UpdateUserRequest.MetaValues));

        var edit = await client.Request(_apiUrl, "edit", first.Id).GetJsonAsync<UserEditViewModel>();
        edit.User.MetaValues.Should().ContainSingle().Which.StringShort.Should().Be(firstValue.StringShort);
    }

    [IntegrationFact]
    public async Task CreateUser_MissingDeferredRelation_RollsBackUserAndRoles()
    {
        var client = AppFixture.GetClient();
        var field = NewField("related_user", MetaFieldType.Relation) with { ModelName = "User" };
        var type = await CreateType(client, field);
        var value = _fixture.CreateSimpleCreateMetaValueRequest(field.Id, EMetaFieldType.String) with
        {
            StringShort = null,
            ModelId = Guid.NewGuid(),
        };
        var request = NewUser(type, value);
        var failure = await client.Request(_apiUrl).PostJsonAsync(request).ReceiveValidationError();
        failure.Errors.Should().ContainKey(nameof(CreateUserRequest.MetaValues));

        await using var scope = AppFixture.ServiceProvider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MarsDbContext>();
        var ct = TestContext.Current.CancellationToken;
        (await db.Users.AnyAsync(user => user.UserName == request.UserName, ct)).Should().BeFalse();

        var valid = await CreateUser(client, type, value with { ModelId = UserConstants.TestUserId });
        var edit = await client.Request(_apiUrl, "edit", valid.Id).GetJsonAsync<UserEditViewModel>();
        edit.User.MetaValues.Should().ContainSingle().Which.ModelId.Should().Be(UserConstants.TestUserId);
    }

    [IntegrationFact]
    public async Task UpdateUser_MissingDeferredRelation_RollsBackTypeRolesMetadataAndStamp()
    {
        var client = AppFixture.GetClient();
        var originalField = NewField("before");
        var originalType = await CreateType(client, originalField);
        var originalValue = _fixture.CreateSimpleCreateMetaValueRequest(originalField.Id, EMetaFieldType.String);
        var user = await CreateUser(client, originalType, originalValue);

        var field = NewField("related_user", MetaFieldType.Relation) with { ModelName = "User" };
        var targetType = await CreateType(client, field);
        var value = _fixture.UpdateSimpleCreateMetaValueRequest(Guid.NewGuid(), field.Id, EMetaFieldType.String) with
        {
            StringShort = null,
            ModelId = Guid.NewGuid(),
        };

        var ct = TestContext.Current.CancellationToken;
        await using var scope = AppFixture.ServiceProvider.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var cache = scope.ServiceProvider.GetRequiredService<ISecurityStampCache>();
        var priorStamp = (await repo.GetAuthorizedUserInformation(user.Id, ct))!.SecurityStamp;
        cache.Mark(user.Id, priorStamp);

        var request = UpdateRequest(user, value) with { Type = targetType, Roles = ["Admin"], FirstName = "rollback" };
        var failure = await client.Request(_apiUrl).PutJsonAsync(request).ReceiveValidationError();
        failure.Errors.Should().ContainKey(nameof(UpdateUserRequest.MetaValues));

        var persisted = (await repo.GetDetail(user.Id, ct))!;
        persisted.Type.Should().Be(originalType);
        persisted.FirstName.Should().Be(user.FirstName);
        persisted.Roles.Should().BeEquivalentTo(user.Roles);
        persisted.MetaValues[originalField.Key].Id.Should().Be(originalValue.Id);
        persisted.MetaValues[originalField.Key].StringShort.Should().Be(originalValue.StringShort);
        (await repo.GetAuthorizedUserInformation(user.Id, ct))!.SecurityStamp.Should().Be(priorStamp);
        cache.TryGetNewStamp(user.Id, out var currentStamp).Should().BeTrue();
        currentStamp.Should().Be(priorStamp);

        var updated = await client.Request(_apiUrl).PutJsonAsync(request with
        {
            MetaValues = [value with { ModelId = UserConstants.TestUserId }],
        }).CatchUserActionError().ReceiveJson<UserDetailResponse>();
        updated.Type.Should().Be(targetType);
        updated.Roles.Should().BeEquivalentTo(["Admin"]);
        updated.MetaValues.Keys.Should().ContainSingle().Which.Should().Be(field.Key);
        cache.TryGetNewStamp(user.Id, out var updatedStamp).Should().BeTrue();
        updatedStamp.Should().NotBe(priorStamp);
    }

    [IntegrationFact]
    public async Task UpdateUser_StaleIdentityStamp_RejectsWriteAndKeepsCommittedMetadata()
    {
        var client = AppFixture.GetClient();
        var field = NewField("number");
        var type = await CreateType(client, field);
        var input = _fixture.CreateSimpleCreateMetaValueRequest(field.Id, EMetaFieldType.String);
        var user = await CreateUser(client, type, input);
        var value = _fixture.UpdateSimpleCreateMetaValueRequest(input.Id, field.Id, EMetaFieldType.String);
        var ct = TestContext.Current.CancellationToken;

        await using var scope = AppFixture.ServiceProvider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MarsDbContext>();
        await db.Users.SingleAsync(entity => entity.Id == user.Id, ct);
        var repository = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var service = scope.ServiceProvider.GetRequiredService<IUserService>();
        var stale = await service.EnrichQuery(UpdateRequest(user, value with { StringShort = "stale" }), ct);

        await client.Request(_apiUrl).PutJsonAsync(UpdateRequest(user, value with { StringShort = "winner" }))
            .CatchUserActionError();
        await Assert.ThrowsAsync<ExpiredVersionTokenException>(() => repository.Update(stale, ct));
        var persisted = (await repository.GetDetail(user.Id, ct))!;
        persisted.MetaValues[field.Key].StringShort.Should().Be("winner");
    }

    [IntegrationFact]
    public async Task CreateUser_FieldOfAnotherType_ReturnsValidationError()
    {
        var client = AppFixture.GetClient();
        var field = NewField("foreign");
        await CreateType(client, field);
        var target = await CreateType(client);
        var value = _fixture.CreateSimpleCreateMetaValueRequest(field.Id, EMetaFieldType.String);

        var failure = await client.Request(_apiUrl).PostJsonAsync(NewUser(target, value)).ReceiveValidationError();
        failure.Errors.Should().ContainKey(nameof(CreateUserRequest.MetaValues));
    }

    CreateMetaFieldRequest NewField(string key, MetaFieldType type = MetaFieldType.String)
        => _fixture.Create<CreateMetaFieldRequest>() with
        {
            Key = key,
            Type = type,
            Default = null,
            IsNullable = true,
            IsMultiple = false,
            MinValue = null,
            MaxValue = null,
            ModelName = null,
            Hidden = false,
            Disabled = false,
            Variants = [],
        };

    async Task<IFlurlClient> Login(string login, string password)
    {
        var client = AppFixture.GetClient(isAnonymous: true);
        var auth = await client.Request("/api/Account/Login").PostJsonAsync(new AuthCredentialsRequest
        {
            Login = login,
            Password = password,
        }).ReceiveJson<AuthResultResponse>();
        auth.IsAuthSuccessful.Should().BeTrue();
        return client.WithOAuthBearerToken(auth.Token!);
    }

    async Task<string> CreateType(IFlurlClient client, params CreateMetaFieldRequest[] fields)
    {
        var request = _fixture.Create<CreateUserTypeRequest>() with { MetaFields = fields };
        await client.Request("/api/UserType").PostJsonAsync(request).CatchUserActionError();
        return request.TypeName;
    }

    CreateUserRequest NewUser(string type, params CreateMetaValueRequest[] values)
    {
        var userName = $"meta_{Guid.NewGuid():N}"[..24];
        return _fixture.Create<CreateUserRequest>() with
        {
            UserName = userName,
            FirstName = type,
            Email = $"{userName}@example.com",
            Type = type,
            MetaValues = values,
        };
    }

    Task<UserDetailResponse> CreateUser(IFlurlClient client, string type, params CreateMetaValueRequest[] values)
        => client.Request(_apiUrl).PostJsonAsync(NewUser(type, values)).CatchUserActionError().ReceiveJson<UserDetailResponse>();

    static UpdateUserRequest UpdateRequest(UserDetailResponse user, params UpdateMetaValueRequest[] values)
        => new()
        {
            Id = user.Id,
            UserName = user.UserName,
            FirstName = user.FirstName,
            LastName = user.LastName,
            MiddleName = user.MiddleName,
            Email = user.Email,
            Roles = user.Roles,
            PhoneNumber = user.PhoneNumber,
            BirthDate = user.BirthDate,
            Gender = user.Gender,
            AvatarUrl = user.AvatarUrl,
            About = user.About,
            Type = user.Type,
            MetaValues = values,
        };
}
