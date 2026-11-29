using System.Net;
using System.Text.Json;
using Mars.Plugin.Contracts.Catalog;

namespace Mars.PreviewStudio;

/// <summary>
/// In-process фейковый каталог плагинов для сцены маркетплейса: тот же контракт, что у
/// catalog.mdimai666.ru (/api/plugins, /api/plugins/{id}, /api/plugins/{id}/reviews).
/// Подключается к фикстуре переменными PluginCatalog__Url / PluginCatalog__Enabled
/// (секция опции PluginCatalog берётся из конфигурации, env-провайдер по умолчанию)
/// до InitializeAsync — реальный каталог из тестовой сети недоступен, а в README
/// нужны наполненные карточки, а не баннер «каталог не ответил».
/// </summary>
internal sealed class FakeCatalog : IDisposable
{
    private readonly HttpListener _listener = new();

    private static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);

    public string Url { get; }

    public FakeCatalog(int port)
    {
        Url = $"http://localhost:{port}";
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();

        _ = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                return; // слушатель остановлен (Dispose)
            }

            try
            {
                Handle(ctx);
            }
            catch
            {
                // оборванное соединение клиента — игнорируем, цикл не роняем
            }
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url!.AbsolutePath.TrimEnd('/');

        object? body = path switch
        {
            "/api/plugins" => new CatalogPagedResponse<CatalogPluginDto>(Plugins, Plugins.Length, 1, Plugins.Length),
            var p when p.StartsWith("/api/plugins/", StringComparison.Ordinal) && p.EndsWith("/reviews") =>
                new CatalogPagedResponse<CatalogReviewDto>([], 0, 1, 20),
            var p when p.StartsWith("/api/plugins/", StringComparison.Ordinal) =>
                Plugins.FirstOrDefault(s => string.Equals(
                    s.PackageId,
                    Uri.UnescapeDataString(p["/api/plugins/".Length..]),
                    StringComparison.OrdinalIgnoreCase)),
            _ => null,
        };

        if (body is null)
        {
            ctx.Response.StatusCode = (int)HttpStatusCode.NotFound;
        }
        else
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), JsonWeb);
            ctx.Response.ContentType = "application/json";
            ctx.Response.StatusCode = (int)HttpStatusCode.OK;
            ctx.Response.OutputStream.Write(json);
        }

        ctx.Response.Close();
    }

    public void Dispose() => _listener.Close();

    private static CatalogPluginDto Plugin(
        string id, string name, string summary, string category, string[] tags,
        double rating, int reviews, long downloads, bool recommended = false, string version = "0.7.0") =>
        new(
            PackageId: $"mdimai666.{id}",
            DisplayName: name,
            Summary: summary,
            Description: summary,
            AuthorName: "mdimai666",
            RepositoryUrl: $"https://github.com/mdimai666/{id}",
            HomepageUrl: null,
            LicenseUrl: null,
            IconUrl: null,
            Tags: tags,
            Category: category,
            Status: "published",
            IsRecommended: recommended,
            MarsVersionMin: "0.8.0",
            MarsVersionMax: null,
            LatestVersion: version,
            TotalDownloads: downloads,
            AvgRating: rating,
            ReviewsCount: reviews,
            CreatedAt: new DateTimeOffset(2025, 3, 10, 0, 0, 0, TimeSpan.Zero),
            UpdatedAt: new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero));

    private static readonly CatalogPluginDto[] Plugins =
    [
        Plugin("MarsTelegramPlugin", "Telegram", "Notifications, inline bots and message nodes for Mars flows",
            "Integrations", ["mars", "telegram", "notify"], 4.6, 128, 4200, recommended: true),
        Plugin("MarsExcelPlugin", "Excel Reports", "Export any data source and posts to XLSX with templates",
            "Data", ["excel", "reports", "export"], 4.8, 96, 3800, recommended: true),
        Plugin("MarsYandexGPTPlugin", "YandexGPT", "YandexGPT and Semantic Kernel connectors for AI nodes",
            "AI", ["ai", "llm", "semantic-kernel"], 4.7, 77, 2650, recommended: true),
        Plugin("MarsDockerPlugin", "Docker Manager", "Manage containers, images and volumes from the admin panel",
            "Infrastructure", ["docker", "containers"], 4.4, 54, 2100),
        Plugin("MarsMqttPlugin", "MQTT IoT", "Device communication nodes: publish, subscribe, smart-home flows",
            "Integrations", ["mqtt", "iot"], 4.5, 41, 1850, recommended: true),
        Plugin("MarsS3StoragePlugin", "S3 Storage", "Put file storage of posts and media on any S3-compatible bucket",
            "Data", ["storage", "s3"], 4.2, 33, 1420),
        Plugin("MarsWebhooksPlugin", "Webhooks", "Inbound webhook endpoints as visual nodes",
            "Integrations", ["webhook", "api"], 4.3, 28, 980),
        Plugin("MarsBackupPlugin", "DB Backup", "Scheduled backups of PostgreSQL, MsSQL and MySQL sources",
            "Infrastructure", ["backup", "postgres"], 4.1, 19, 760),
        Plugin("MarsSeoPlugin", "SEO Toolkit", "Sitemaps, meta tags and Open Graph for multi-front sites",
            "CMS", ["seo", "sitemap"], 4.0, 15, 540),
        Plugin("MarsPaymentsPlugin", "Payments", "CloudKassa and YooKassa checkout nodes for product post types",
            "Commerce", ["payments", "checkout"], 3.9, 11, 430),
    ];
}
