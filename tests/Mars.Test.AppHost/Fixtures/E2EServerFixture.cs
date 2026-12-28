using System.Net;
using System.Net.Sockets;
using Flurl.Http;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Contexts;
using Mars.Identity.Abstractions.Dto.Users;
using Mars.Identity.Abstractions.Repositories;
using Mars.Identity.Abstractions.Services;
using Mars.Identity.Contracts.Options;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Interfaces;
using Mars.Options.Abstractions.Services;
using Mars.Server.Abstractions.Models;
using Mars.Server.Abstractions.Services;
using Mars.Server.Contracts.Options;
using Mars.Server.Startup;
using Mars.Storage.Services;
using Mars.SiteEngine.Abstractions.WebSite;
using Mars.SiteEngine.Abstractions.WebSite.Interfaces;
using Mars.SiteEngine.Host.Services;
using Mars.Test.Common.Constants;
using Mars.Test.Common.FixtureCustomizes;
using Mars.Test.Common.Helpers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Mars.E2E.Tests.Fixtures;

public class E2EServerFixture : IAsyncLifetime
{
    protected string? SkipTest => TestConstants.SkipTest;
    public string WizardConfigPath { get; } = Path.Combine(Path.GetTempPath(), $"mars-setup-{Guid.NewGuid():N}.json");

    public virtual IDatabaseFixture DbFixture { get; } = new DatabaseFixture();

    /// <summary>Ссылки на сид-сущности БД текущей фикстуры (заполняются в Seed, per-fixture).</summary>
    public TestEntityRefs Catalog { get; private set; } = TestEntityRefs.CreateDefault();

    public IServiceProvider ServiceProvider => _app.Services;
    public IConfigurationRoot Configuration => (IConfigurationRoot)_app.Configuration;

    private WebApplication _app = default!;
    private TokenGenerator _tokenGenerator;
    private string? _bearerTokenValue;
    public string BearerTokenValue => _bearerTokenValue ??= _tokenGenerator.GenerateTokenWithClaims();
    public string BearerToken => $"{JwtBearerDefaults.AuthenticationScheme} {BearerTokenValue}";

    public string BaseUrl { get; }

    public MarsDbContext MarsDbContext() => ServiceProvider.GetRequiredService<MarsDbContext>();
    public IFlurlClient GetClient(bool isAnonymous = false)
        => isAnonymous
            ? new FlurlClient(BaseUrl)
            : new FlurlClient(BaseUrl).WithOAuthBearerToken(BearerTokenValue);

    public E2EServerFixture()
    {
        var port = GetFreePort();
        BaseUrl = $"http://localhost:{port}";
        _tokenGenerator = new(BaseUrl);
    }

    private async Task SetupAppFactory()
    {
        var contentRootPath = SolutionPathHelper.Resolve("src", "Mars.WebApp");
        var wwwRoot = Path.Combine(contentRootPath, "wwwroot");
        var options = new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(Program).Assembly.GetName().Name!,
            EnvironmentName = "Test",
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = wwwRoot
        };

        var builder = WebApplication.CreateBuilder(options);
        builder.Configuration.AddInMemoryCollection([
                                    new ("ConnectionStrings:DefaultConnection", DbFixture.ApplicationConnectionString),
                                    new ("AppDatabaseMigrationOptions:AutoMigrate", "false")
                                ]);

        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Test");
        MarsWebAppStartup.ConfigureBuilder(builder, []);

        builder.Services.Replace(ServiceDescriptor.Singleton(new Mars.Setup.SetupService { ConfigPath = WizardConfigPath }));
        builder.Services.Replace(ServiceDescriptor.KeyedSingleton<IFileStorage, InMemoryFileStorage>("data"));
        builder.Services.Replace(ServiceDescriptor.Singleton<IKeyMaterialService, TestKeyMaterialService>(sp => _tokenGenerator.KeyMaterialService));
        builder.Services.AddSingleton<IPluginManagerWrapperForTests, PluginManagerWrapperForTests>();

        var app = builder.Build();
        await MarsWebAppStartup.ConfigureApp(app, builder, []);
        app.Urls.Add(BaseUrl);

        var env = builder.Environment;// app.Services.GetRequiredService<IWebHostEnvironment>();
        var files = env.WebRootFileProvider.GetDirectoryContents("/");
        var count = files.Count(); //Это удобно для отслеживания подключения всех нужных файлов. Сейчас их должно быть 11.

        _app = app;

        await app.StartAsync();
    }

    public async ValueTask InitializeAsync()
    {
        if (SkipTest is not null)
        {
            return;
        }

        await DbFixture.InitializeAsync();

        await SetupAppFactory();
        await Task.Delay(1000);
    }

    public async ValueTask DisposeAsync()
    {
        if (SkipTest is not null)
        {
            return;
        }

        await _app.StopAsync();
        await _app.DisposeAsync();

        File.Delete(WizardConfigPath);
        await DbFixture.DisposeAsync();
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void ResetMocks()
    {

    }

    public async Task Seed()
    {
        using var scope = ServiceProvider.CreateScope();
        await using var ef = DbFixture.DbContext;
        ef.ChangeTracker.Clear();
        var logger = ServiceProvider.GetRequiredService<ILogger<Program>>();
        MarsDbStartup.SeedData(ServiceProvider, Configuration, logger, true);

        var optionService = scope.ServiceProvider.GetRequiredService<IOptionService>();
        optionService.GetOption<SiteSettings>().SiteUrl = BaseUrl;
        optionService.SaveOption(optionService.GetOption<SiteSettings>());
        // E2E много раз логинится с одного IP (localhost) — поднять лимит, боевой дефолт не менять
        optionService.SetOptionOnMemory(new AuthProtectionOption { RateMaxRequestsPerWindow = 10000 });

        var userRepo = scope.ServiceProvider.GetRequiredService<IUserRepository>();

        var user = UserConstants.TestUser;
        await userRepo.Create(new CreateUserQuery
        {
            Email = user.Email,
            FirstName = user.FirstName,
            LastName = user.LastName,
            Roles = ["Admin"],
            Password = UserConstants.TestUserPassword,
            UserName = user.UserName,
            Id = user.Id,
            AvatarUrl = user.AvatarUrl,

            Type = user.Type,
            MetaValues = [],
        }, default);

        var postTypes = await ef.PostTypes.AsNoTracking().ToDictionaryAsync(s => s.TypeName);
        var userTypes = await ef.UserTypes.AsNoTracking().ToDictionaryAsync(s => s.TypeName);
        var postCategoryTypes = await ef.PostCategoryTypes.AsNoTracking().ToDictionaryAsync(s => s.TypeName);
        ef.ChangeTracker.Clear();

        if (postTypes.Count == 0 || userTypes.Count == 0 || postCategoryTypes.Count == 0)
        {
            throw new InvalidOperationException("PostTypes or UserTypes or PostCategoryTypes is empty after seeding data");
        }

        Catalog = new TestEntityRefs(postTypes, userTypes, postCategoryTypes);

        ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();
    }

    public async Task WarmupRenderer()
    {
        var af = ServiceProvider.GetRequiredService<IWebRenderEngineLocator>().GetAppFrontForUrl("/")
            ?? throw new InvalidOperationException("Front for url '/' not found");
        var tsv = af.Features.Get<IWebTemplateService>();
        var processor = new WebSiteRequestProcessor(ServiceProvider, tsv.Template);
        await processor.RenderPage(af, new WebClientRequest(new Uri(BaseUrl)), tsv.Template.IndexPage, new(), default);
    }
}
