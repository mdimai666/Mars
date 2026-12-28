using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Contracts.NavMenus;
using Mars.Cms.Host.Controllers;
using Mars.Data.Repositories;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Extensions;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Mars.Integration.Tests.Controllers.NavMenus;

/// <seealso cref="Mars.Cms.Host.Controllers.NavMenuController"/>
public class CreateNavMenuTests : ApplicationTests
{
    const string _apiUrl = "/api/NavMenu";

    public CreateNavMenuTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task CreateNavMenu_Request_Unauthorized()
    {
        //Arrange
        _ = nameof(NavMenuController.Create);
        _ = nameof(NavMenuRepository.Create);
        var client = AppFixture.GetClient(true);

        var request = _fixture.Create<CreateNavMenuRequest>();

        //Act
        var result = await client.Request(_apiUrl).AllowAnyHttpStatus().PostJsonAsync(request);

        //Assert
        result.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
    }

    [IntegrationFact]
    public async Task CreateNavMenu_AdminAfterAnonymousMenuRead_Succeeds()
    {
        //Arrange
        _ = nameof(NavMenuController.Create);
        _ = nameof(NavMenuRepository.Create);
        var publicPage = await AppFixture.GetClient(true).Request("/vm/ViewModel/InitialSiteDataViewModel").GetAsync();
        publicPage.StatusCode.Should().Be(StatusCodes.Status200OK);
        var client = AppFixture.GetClient();

        var request = _fixture.Create<CreateNavMenuRequest>();

        //Act
        var res = await client.Request(_apiUrl).PostJsonAsync(request).CatchUserActionError();
        var resultId = await res.GetJsonAsync<Guid>();

        //Assert
        res.StatusCode.Should().Be(StatusCodes.Status201Created);
        resultId.Should().NotBeEmpty();
        var ef = AppFixture.MarsDbContext();
        var dbNavMenu = ef.NavMenus.AsNoTracking().FirstOrDefault(s => s.Id == resultId);
        dbNavMenu.Should().NotBeNull();
        dbNavMenu.Title.Should().Be(request.Title);
    }

    [IntegrationFact]
    public async Task CreateNavMenu_InvalidModelRequest_ValidateError()
    {
        //Arrange
        _ = nameof(NavMenuController.Create);
        _ = nameof(NavMenuService.Create);
        var client = AppFixture.GetClient();

        var request = _fixture.Create<CreateNavMenuRequest>();
        request = request with
        {
            Title = string.Empty,
        };

        //Act
        var result = await client.Request(_apiUrl).PostJsonAsync(request).ReceiveValidationError();

        //Assert
        result.Should().NotBeNull();
        result.Errors.ValidateSatisfy(new()
        {
            [nameof(NavMenuDetailResponse.Title)] = ["*Title*required*"],
        });
    }

}
