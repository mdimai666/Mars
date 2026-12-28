using Mars.Setup;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Mars.Pages.Setup;

public class DatabaseModel : PageModel
{
    private readonly SetupService _setupService;

    [BindProperty]
    public string Host { get; set; } = "127.0.0.1";

    [BindProperty]
    public int Port { get; set; } = 5432;

    [BindProperty]
    public string Database { get; set; } = "mars";

    [BindProperty]
    public string Username { get; set; } = "mars";

    [BindProperty]
    public string Password { get; set; } = "";

    [BindProperty]
    public string Migrator { get; set; } = "mars_migrator";

    [BindProperty]
    public string MigrationPassword { get; set; } = "";

    [BindProperty]
    public string? Owner { get; set; } = "mars_owner";

    public string? TestResult { get; set; }
    public bool TestSuccess { get; set; }

    public DatabaseModel(SetupService setupService)
    {
        _setupService = setupService;
    }

    public IActionResult OnGet()
    {
        // Restore from service if going back
        Host = _setupService.DbHost;
        Port = _setupService.DbPort;
        Database = _setupService.DbName;
        Username = _setupService.DbUser;
        Password = _setupService.DbPassword;
        TestResult = null;
        return Page();
    }

    public async Task<IActionResult> OnPostTestDbAsync()
    {
        var (success, message) = await _setupService.TestDatabaseConnectionAsync(
            Host, Port, Database, Username, Password);

        TestResult = message;
        TestSuccess = success;
        return Page();
    }

    public async Task<IActionResult> OnPostNextAsync()
    {
        // Auto-validate connection before proceeding
        var (success, message) = await _setupService.TestDatabaseConnectionAsync(
            Host, Port, Database, Username, Password);

        if (!success)
        {
            TestResult = message;
            TestSuccess = false;
            return Page();
        }

        try
        {
            await _setupService.InstallDatabaseAsync(Host, Port, Database, Username, Migrator, MigrationPassword, Owner ?? "");
        }
        catch (Exception ex)
        {
            TestResult = $"Ошибка установки схемы PostgreSQL. {ex.Message}";
            return Page();
        }

        // Save to service
        _setupService.DbHost = Host;
        _setupService.DbPort = Port;
        _setupService.DbName = Database;
        _setupService.DbUser = Username;
        _setupService.DbPassword = Password;

        return RedirectToPage("/setup/site");
    }
}
