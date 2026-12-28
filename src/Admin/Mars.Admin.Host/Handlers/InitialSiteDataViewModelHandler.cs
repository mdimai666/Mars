using Mars.Admin.Contracts.ViewModels;
using Mars.Cms.Abstractions.Mappings.NavMenus;
using Mars.Cms.Abstractions.Mappings.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Identity.Abstractions.Interfaces;
using Mars.Identity.Abstractions.Mappings.Users;
using Mars.Options.Abstractions.Mappings;
using Mars.Options.Abstractions.Services;
using Mars.Server.Contracts.Options;
using Mars.XActions.Abstractions.Managers;
using Microsoft.AspNetCore.Http;

namespace Mars.Admin.Host.Handlers;

public class InitialSiteDataViewModelHandler(IOptionService optionService,
                                            INavMenuService navMenuService,
                                            IPostTypeRepository postTypeRepository,
                                            IRequestContext requestContext,
                                            IActionManager actionManager)
    : IInitialSiteDataViewModelHandler
{
    public async Task<InitialSiteDataViewModel> Handle(HttpRequest httpRequest, bool devAdminPageData, CancellationToken cancellationToken)
    {
        var menus = navMenuService.GetAppInitialDataMenus(devAdminPageData);

        var options = optionService.GetOptionsForInitialSiteData();

        if (options.Count > 50) throw new Exception("too much from options");

        var postTypes = await postTypeRepository.ListAllDetail(cancellationToken);

        var userPrimaryInfo = requestContext.User!?.ToPrimaryInfo();

        return new InitialSiteDataViewModel
        {
            SiteSettings = optionService.GetOption<SiteSettings>(),
            UserPrimaryInfo = userPrimaryInfo,
            PostTypes = postTypes.Select(PostTypeMapping.ToAdminPanelItemResponse).ToList(),
            NavMenus = menus.Select(NavMenuMapping.ToResponse).ToList(),
            Options = options.Select(OptionMapping.ToResponse).ToList(),
            XActions = actionManager.XActions,
        };
    }
}
