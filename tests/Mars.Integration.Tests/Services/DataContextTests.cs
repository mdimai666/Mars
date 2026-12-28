using System.Security.Claims;
using System.Text.Json.Serialization;
using FluentAssertions;
using Flurl.Http;
using Mars.Identity.Abstractions.Dto.Users;
using Mars.Identity.Abstractions.Interfaces;
using Mars.Identity.Abstractions.Services;
using Mars.Identity.Host.Authentication;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.TestControllers;
using Mars.Test.Common.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Integration.Tests.Services;

public sealed class DataContextTests : ApplicationTests
{
    const string _apiUrl = "/api-test/TestApi1/";

    public DataContextTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task DataContext_AuthorizedUserDataResponse_RespondsWithDataContext()
    {
        //Arrange
        _ = nameof(TestApi1Controller.CheckRequestContext);
        var client = AppFixture.GetClient();

        //Act
        var result = await client.Request(_apiUrl, "CheckRequestContext").GetJsonAsync<RequestContextImpl>();

        //Assert
        result.Should().NotBeNull();
        result.Jwt.Should().Be(ApplicationFixture.BearerToken);
        result.UserName.Should().Be(result.User.UserName);
        result.IsAuthenticated.Should().BeTrue();
        var testUser = UserConstants.TestUser;
        result.UserName.Should().Be(testUser.UserName);
        result.User.Id.Should().Be(testUser.Id);
        result.User.FirstName.Should().Be(testUser.FirstName);
        result.User.LastName.Should().Be(testUser.LastName);
        result.User.Email.Should().Be(testUser.Email);
        result.Claims2.First(s => s.Key == "AspNet.Identity.SecurityStamp").Value.Should().Be(testUser.SecurityStamp);
    }

    [IntegrationFact]
    public async Task DataContext_NonAuthorizedUser_IsEmpty()
    {
        //Arrange
        _ = nameof(TestApi1Controller.CheckRequestContext);
        var client = AppFixture.GetClient(true);

        //Act
        var result = await client.Request(_apiUrl, "CheckRequestContext").GetJsonAsync<RequestContextImpl>();

        //Assert
        result.Should().NotBeNull();
        result.Jwt.Should().BeNullOrEmpty();
        result.UserName.Should().BeNullOrEmpty();
        result.IsAuthenticated.Should().BeFalse();
        result.User.Should().BeNull();
    }

    [IntegrationFact]
    public async Task DataContext_TokenWithoutValidAccountId_DoesNotResolveAdminByName()
    {
        var client = AppFixture.GetClient(true);
        foreach (var invalidId in new[] { null, "invalid", Guid.Empty.ToString() })
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.Name, UserConstants.TestUser.UserName!),
                new(ClaimTypes.Role, "Admin"),
            };
            if (invalidId is not null)
                claims.Add(new Claim(ClaimTypes.NameIdentifier, invalidId));

            var token = AppFixture.CreateTestToken(claims);
            var result = await client.Request(_apiUrl, "CheckRequestContext")
                .WithOAuthBearerToken(token).GetJsonAsync<RequestContextImpl>();
            result.UserName.Should().Be(UserConstants.TestUser.UserName);
            result.IsAuthenticated.Should().BeFalse();
            result.User.Should().BeNull();
            result.Roles.Should().BeNull();
        }
    }

    [IntegrationFact]
    public async Task DataContext_ApiKey_ResolvesLocalAccountId()
    {
        using var scope = AppFixture.ServiceProvider.CreateScope();
        var keys = scope.ServiceProvider.GetRequiredService<IApiKeyService>();
        var created = await keys.Create(new() { UserId = UserConstants.TestUserId, Name = "Context regression" },
            TestContext.Current.CancellationToken);
        created.Ok.Should().BeTrue();

        var result = await AppFixture.GetClient(true).Request(_apiUrl, "CheckRequestContext")
            .WithHeader(ApiKeyAuthenticationHandler.HeaderName, created.Data.Key)
            .GetJsonAsync<RequestContextImpl>();

        result.IsAuthenticated.Should().BeTrue();
        result.User!.Id.Should().Be(UserConstants.TestUserId);
        result.Roles.Should().Contain("Admin");
    }

    private class RequestContextImpl : IRequestContext
    {
        [JsonIgnore]
        [JsonPropertyName("ClaimsOld")]
        public ClaimsPrincipal Claims { get; init; } = default!;

        [JsonPropertyName("Claims")]
        public IReadOnlyCollection<KeyValuePair<string, string>> Claims2 { get; init; } = default!;

        public string Jwt { get; init; } = default!;
        public string UserName { get; init; } = default!;
        public bool IsAuthenticated { get; init; } = default!;
        public HashSet<string>? Roles { get; init; } = default!;
        public RequestContextUser? User { get; init; } = default!;
    }
}
