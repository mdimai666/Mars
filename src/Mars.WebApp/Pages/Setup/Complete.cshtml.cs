using Mars.Setup;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mars.Pages.Setup;

public class CompleteModel : PageModel
{
    private readonly SetupService _setupService;

    public CompleteModel(SetupService setupService)
    {
        _setupService = setupService;
    }

    public IActionResult OnGet()
    {
        if (!_setupService.DatabaseInstalled)
            return RedirectToPage("/setup/database");

        if (string.IsNullOrEmpty(_setupService.AdminEmail) || string.IsNullOrEmpty(_setupService.AdminPassword))
        {
            return RedirectToPage("/setup/user");
        }

        // Write config file with all collected data
        _setupService.WriteLocalConfig();

        return Page();
    }

    public IActionResult OnGetFinish()
    {
        if (!_setupService.DatabaseInstalled || !System.IO.File.Exists(_setupService.ConfigPath))
            return RedirectToPage("/setup/database");

        // Signal wizard host to stop — main application will start after
        SetupWizardHost.SignalComplete();
        return Page();
    }
}
