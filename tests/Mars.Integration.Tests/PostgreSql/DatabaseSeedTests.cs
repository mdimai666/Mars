using FluentAssertions;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Server.Startup;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public class DatabaseSeedTests(ApplicationFixture fixture) : ApplicationTests(fixture)
{
    [IntegrationFact]
    public async Task SeedData_SecondRuntimeStartup_PreservesDemoContentAndUsers()
    {
        var ct = TestContext.Current.CancellationToken;
        var settings = AppFixture.Configuration;
        settings.GetConnectionString("MigrationConnection").Should().BeNull();
        settings.GetValue<bool>("AppDatabaseMigrationOptions:AutoMigrate").Should().BeFalse();
        await using var runtime = new NpgsqlConnection(settings.GetConnectionString("DefaultConnection"));
        await runtime.OpenAsync(ct);
        await using var snapshot = new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'post', cms.read_post(NULL, NULL, 'post', 'helloworld'),
                'menus', (SELECT jsonb_agg(id ORDER BY id) FROM cms.read_active_nav_menus(NULL, NULL)),
                'users', (SELECT jsonb_agg(id ORDER BY id) FROM core.users)
            )::text
            """, runtime);
        var before = (string)(await snapshot.ExecuteScalarAsync(ct))!;
        before.Should().Contain("Hello world!").And.NotContain("\"menus\": null");

        var restart = new ConfigurationBuilder().AddConfiguration(settings)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Setup:AdminEmail"] = "other@example.org" }).Build();
        AppFixture.ServiceProvider.SeedData(restart, NullLogger.Instance, false);

        (await snapshot.ExecuteScalarAsync(ct)).Should().Be(before);
    }
}
