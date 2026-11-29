using System.Diagnostics;
using System.Globalization;
using Bogus;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Services;
using Mars.E2E.Tests.Fixtures;
using Mars.Identity.Abstractions.Interfaces;
using Mars.Identity.Contracts.Auth;
using Mars.Nodes.Abstractions.Services;
using Mars.Nodes.Core;
using Mars.Nodes.Core.Examples.Nodes;
using Mars.Nodes.Core.Nodes.Common;
using Mars.Nodes.Core.Utils;
using Mars.Options.Abstractions.Services;
using Mars.SiteEngine.Contracts.Options;
using Mars.Test.Common.Constants;
using Flurl.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Mars.PreviewStudio;

/// <summary>
/// Студия GIF-превью продукта для README.
///
/// Хост — E2EServerFixture (как в тестах): Testcontainers-Postgres, InMemory-хранилище "data",
/// MarsDbStartup.SeedData + тестовый юзер. Поэтому личные данные разработчика не попадают в кадры
/// и диск не трогается: flows.json инстанса не перезаписывается (Deploy пишет в память),
/// мок-посты живут в контейнерной БД, файлы фронтов копируются в память.
///
/// Моки для витринных сцен:
/// - ноды: INodeService.Deploy из пары готовых Examples (HtmlParse Habr + Schedule) + FlowNode;
/// - посты: как CreateMockPostsAct (Bogus, 10 шт., тип post);
/// - фронты: копирование src/Mars.WebApp/data/fronts/default в InMemory-хранилище.
///
/// Запуск:
///   dotnet run --project tools/Mars.PreviewStudio                    # снять кадры + склеить GIF
///   dotnet run --project tools/Mars.PreviewStudio -- --skip-capture  # переклеить из существующих кадров
///
/// Требуется: Docker Desktop (Testcontainers), ffmpeg в PATH (winget install --id Gyan.FFmpeg -e),
/// системный Edge (Playwright channel msedge, браузер докачивать не нужно).
/// </summary>
public static class Program
{
    private const int ViewportWidth = 1280;
    private const int ViewportHeight = 800;
    private const string MockPostType = "post";
    private const int MockPostCount = 10;

    private static readonly CultureInfo inv = CultureInfo.InvariantCulture;

    public static async Task<int> Main(string[] args)
    {
        // DatabaseFixture читает appsettings.json из CWD — как в test-all.ps1, работаем из bin
        Directory.SetCurrentDirectory(AppContext.BaseDirectory);

        var o = Options.Parse(args);

        var repoRoot = FindRepoRoot();
        var framesDir = Path.Combine(repoRoot, o.FramesDir);
        var outPath = Path.Combine(repoRoot, o.Out);

        if (!o.SkipCapture)
        {
            var exit = await CaptureAsync(o, repoRoot, framesDir);
            if (exit != 0) return exit;
        }

        return BuildGif(o, framesDir, outPath);
    }

    // --- Capture ------------------------------------------------------------

    private static async Task<int> CaptureAsync(Options o, string repoRoot, string framesDir)
    {
        if (!IsDockerAvailable())
        {
            Console.Error.WriteLine("Docker не отвечает — фикстура поднимает Postgres через Testcontainers. " +
                                    "Запустите Docker Desktop и повторите.");
            return 2;
        }

        // Фейковый каталог маркетплейса до старта фикстуры: секция PluginCatalog читается из
        // конфигурации (env-провайдер по умолчанию), реальный catalog.mdimai666.ru из тестовой сети недоступен
        using var catalog = new FakeCatalog(GetFreePort());
        Environment.SetEnvironmentVariable("PluginCatalog__Url", catalog.Url);
        Environment.SetEnvironmentVariable("PluginCatalog__Enabled", "true");

        var fixture = new E2EServerFixture();
        await fixture.InitializeAsync();

        try
        {
            await fixture.Seed();
            var firstPostId = await SeedMockContentAsync(fixture.ServiceProvider, repoRoot);

            using var playwright = await Playwright.CreateAsync();
            var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Channel = "msedge",
                Headless = !o.Headed,
            });

            var context = await browser.NewContextAsync();

            // авторизация как в BaseE2ETests: cookie штатного логина + токен в localStorage
            await context.AddInitScriptAsync($"localStorage.setItem('authToken', '{fixture.BearerTokenValue}');");

            var login = await fixture.GetClient(true)
                                     .Request("/api/Account/Login")
                                     .PostJsonAsync(new AuthCredentialsRequest
                                     {
                                         Login = UserConstants.TestUserUsername,
                                         Password = UserConstants.TestUserPassword,
                                     });

            var authCookie = login.Cookies.FirstOrDefault();
            if (authCookie is null)
            {
                Console.Error.WriteLine("Логин /api/Account/Login не вернул cookie.");
                return 1;
            }

            await context.AddCookiesAsync([
                new Cookie
                {
                    Name = authCookie.Name,
                    Value = authCookie.Value,
                    Domain = authCookie.Domain ?? "localhost",
                    Path = authCookie.Path,
                    HttpOnly = authCookie.HttpOnly,
                    Secure = authCookie.Secure,
                    SameSite = SameSiteAttribute.Lax,
                    Expires = authCookie.Expires?.ToUnixTimeSeconds() ?? -1,
                },
            ]);

            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(ViewportWidth, ViewportHeight);

            Directory.CreateDirectory(framesDir);
            foreach (var stale in Directory.GetFiles(framesDir, "*.png"))
                File.Delete(stale);

            var scenes = BuildScenes(firstPostId);
            var failed = new List<string>();

            foreach (var scene in scenes)
            {
                var file = Path.Combine(framesDir, $"{scene.Name}.png");
                try
                {
                    await page.GotoAsync(fixture.BaseUrl + scene.Url, new()
                    {
                        WaitUntil = WaitUntilState.NetworkIdle,
                        Timeout = 90_000,
                    });

                    // стабилизация SPA (WASM-админка дорисовывает после network-idle)
                    await page.WaitForTimeoutAsync((float)(scene.SettleMs * o.SettleScale));

                    await page.ScreenshotAsync(new() { Path = file, FullPage = false });
                    Console.WriteLine($"[capture] {scene.Name} -> {file}");
                }
                catch (Exception ex)
                {
                    failed.Add($"{scene.Name}: {ex.Message}");
                    Console.Error.WriteLine($"[capture] FAILED {scene.Url}: {ex.Message}");
                }
            }

            await browser.CloseAsync();

            if (failed.Count > 0)
            {
                Console.Error.WriteLine("Не сняты сцены:" + Environment.NewLine + string.Join(Environment.NewLine, failed));
                return 1;
            }

            return 0;
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // --- Mock content -------------------------------------------------------

    private static async Task<Guid> SeedMockContentAsync(IServiceProvider sp, string repoRoot)
    {
        // 1. Ноды: витринный флоу из готовых Examples. Deploy пишет flows.json в InMemory-хранилище —
        //    диск с реальным nodes/flows.json разработчика не затрагивается.
        // Примеры взяты ветвящиеся (switch на 3 выхода, foreach с обратным проводом) и побольше;
        // координаты билдера нормализуются в строки-боксы, иначе цепочки залезают за край канваса.
        var flow = new FlowNode { Name = "Demo flows", X = 20, Y = 0 };
        var showcase = new List<Node> { flow };

        PlaceExample(showcase, flow, new HtmlParseNodeParseHabrPostsTitleExample1().Handle(null!), boxX: 60, boxY: 10);
        PlaceExample(showcase, flow, new SwitchNodeStringCompareExample().Handle(null!), boxX: 60, boxY: 150);
        PlaceExample(showcase, flow, new ForeachNodeIterateStringLettersExample1().Handle(null!), boxX: 60, boxY: 420);

        var deploy = sp.GetRequiredService<INodeService>().Deploy(showcase);
        Console.WriteLine($"[mock] nodes deploy: {(deploy.Ok ? "ok" : deploy.Message)}");

        // 2. Посты: как CreateMockPostsAct (Bogus) — тип post, статус из сид-PostType
        var postService = sp.GetRequiredService<IPostService>();
        var postType = sp.GetRequiredService<IMetaModelTypesLocator>().GetPostTypeByName(MockPostType);
        var statusSlug = postType.PostStatusList.FirstOrDefault()?.Slug ?? "";
        var faker = new Faker("ru");

        var firstPostId = Guid.Empty;
        for (var i = 0; i < MockPostCount; i++)
        {
            var detail = await postService.Create(new CreatePostQuery
            {
                Title = faker.Commerce.ProductName(),
                Content = "<p>" + faker.Lorem.Paragraphs(1, 3, "</p><p>") + "</p>",
                Excerpt = "",
                LangCode = "ru",
                MetaValues = [],
                Slug = $"post-mock-{i}",
                Status = statusSlug,
                Tags = ["mock"],
                Type = MockPostType,
                UserId = UserConstants.TestUser.Id,
                CategoryIds = [],
            }, default);

            if (i == 0) firstPostId = detail.Id;
        }
        Console.WriteLine($"[mock] posts created: {MockPostCount}");

        // 3. Фронты: FrontsOption по умолчанию пуст (фронт «default» в живой базе создан визардом),
        //    поэтому регистрируем его сами и кладём демо-дерево в <ContentRoot>/data/fronts/default —
        //    FrontFilesService/рендер-движок работают с filesystem, а ContentRoot фикстуры = bin инструмента.
        var optionService = sp.GetRequiredService<IOptionService>();
        var frontsOption = optionService.GetOption<FrontsOption>();

        if (!frontsOption.Fronts.Any(f => string.Equals(f.Slug, "default", StringComparison.OrdinalIgnoreCase)))
        {
            frontsOption.Fronts.Add(new FrontItem
            {
                Slug = "default",
                Title = "default",
                Url = "",
                EngineId = FrontItem.HandlebarsEngine,
                Enabled = true,
            });
            optionService.SaveOption(frontsOption);
        }

        var frontSrc = Path.Combine(repoRoot, "src", "Mars.WebApp", "data", "fronts", "default");
        var frontDst = Path.Combine(AppContext.BaseDirectory, "data", "fronts", "default");
        CopyDirectory(frontSrc, frontDst);
        Console.WriteLine($"[mock] front 'default' registered, files copied to {frontDst}");

        return firstPostId;
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);

        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dst, Path.GetRelativePath(src, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    /// <summary>
    /// Кладёт пример в бокс канваса: колонки (X билдера = поколения) пересчитываются вплотную
    /// с зазором 40 по фактическим ширин нод, строки — с фиксированным шагом. Иначе цепочки
    /// уезжают за правый край (формула X билдера растёт квадратично) и обрезаются слева.
    /// </summary>
    private static void PlaceExample(List<Node> showcase, FlowNode flow, IReadOnlyCollection<Node> nodes,
                                     float boxX, float boxY)
    {
        var list = nodes.ToList();
        if (list.Count == 0) return;

        var columns = list.Select(s => s.X).Distinct().Order().ToArray();
        var colX = new Dictionary<float, float>();
        var acc = boxX;
        foreach (var col in columns)
        {
            colX[col] = acc;
            acc += list.Where(n => n.X == col).Max(NodesWorkflowBuilder.CalcBodyWidth) + 40;
        }

        var rows = list.Select(s => s.Y).Distinct().Order().ToArray();
        var rowY = new Dictionary<float, float>();
        for (var i = 0; i < rows.Length; i++)
            rowY[rows[i]] = boxY + i * 100;

        foreach (var node in list)
        {
            node.X = colX[node.X];
            node.Y = rowY[node.Y];
            node.Container = flow.Id;
            showcase.Add(node);
        }
    }

    private static (string Name, string Url, int SettleMs)[] BuildScenes(Guid firstPostId)
    {
        var editPostUrl = "/dev/EditPost/post" + (firstPostId == Guid.Empty ? "" : $"/{firstPostId}");

        return
        [
            ("01_dashboard", "/dev/dashboard", 2500),
            ("02_nodes", "/dev/tech/automation", 3500),
            ("03_posts", "/dev/Post", 2000),
            ("04_editpost", editPostUrl, 3000),
            ("05_datasource", "/dev/tech/datasource", 2500),
            ("06_marketplace", "/dev/tech/marketplace", 3500),
            ("07_fronts", "/dev/tech/frontend", 2000),
            ("08_fronteditor", "/dev/tech/frontend/editor/default", 3500),
        ];
    }

    // --- Stitch (ffmpeg) ----------------------------------------------------

    private static int BuildGif(Options o, string framesDir, string outPath)
    {
        var frames = Directory.GetFiles(framesDir, "*.png")
                              .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                              .ToArray();

        if (frames.Length < 2)
        {
            Console.Error.WriteLine($"В {framesDir} кадров PNG: {frames.Length} (нужно >=2). Снимите их прогоном без --skip-capture.");
            return 1;
        }

        var ffmpeg = o.Ffmpeg ?? FindOnPath("ffmpeg");
        if (ffmpeg is null)
        {
            Console.Error.WriteLine("ffmpeg не найден в PATH. Установка: winget install --id Gyan.FFmpeg -e (перезапустить оболочку).");
            return 1;
        }

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y" };

        foreach (var frame in frames)
        {
            args.AddRange(["-loop", "1", "-t", o.HoldSec.ToString(inv), "-i", frame]);
        }

        var perInput = $"fps={o.Fps},scale={o.Width}:-2:flags=lanczos,format=rgba,settb=AVTB";
        var parts = new List<string>();

        for (var i = 0; i < frames.Length; i++)
            parts.Add($"[{i}:v]{perInput}[v{i}]");

        var current = "v0";
        for (var k = 1; k < frames.Length; k++)
        {
            // кумулятивная длительность цепи минус fade: offset_k = k*(Hold-Fade)
            var offset = (k * (o.HoldSec - o.FadeSec)).ToString(inv);
            parts.Add($"[{current}][v{k}]xfade=transition=fade:duration={o.FadeSec.ToString(inv)}:offset={offset}[x{k}]");
            current = $"x{k}";
        }

        parts.Add($"[{current}]split[pal][vid]");
        parts.Add("[pal]palettegen=stats_mode=diff[p]");
        parts.Add("[vid][p]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle[out]");

        args.AddRange(["-filter_complex", string.Join(";", parts), "-map", "[out]", "-gifflags", "+transdiff", outPath]);

        var totalSec = frames.Length * o.HoldSec - (frames.Length - 1) * o.FadeSec;
        Console.WriteLine($"[ffmpeg] {frames.Length} кадров, ~{totalSec.ToString("0.#", inv)} c, {o.Width}px, {o.Fps} fps -> {outPath}");

        var psi = new ProcessStartInfo(ffmpeg) { WorkingDirectory = Path.GetDirectoryName(framesDir) };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)!;
        process.WaitForExit();

        if (process.ExitCode != 0)
        {
            Console.Error.WriteLine($"ffmpeg завершился с кодом {process.ExitCode}.");
            return 1;
        }

        var sizeMb = new FileInfo(outPath).Length / 1024.0 / 1024.0;
        Console.WriteLine($"Готово: {outPath} ({sizeMb.ToString("0.##", inv)} МБ)");
        if (sizeMb > 8)
            Console.WriteLine("ВНИМАНИЕ: >8 МБ — лимит картинок GitHub 10 МБ; уменьшите --width/--fps/--hold.");

        return 0;
    }

    // --- Helpers ------------------------------------------------------------

    private sealed record Options
    {
        public string Out { get; init; } = Path.Combine("assets", "Mars_gif.gif");
        public string FramesDir { get; init; } = Path.Combine("tools", "Mars.PreviewStudio", "frames");
        public int Width { get; init; } = 1000;
        public int Fps { get; init; } = 12;
        public double HoldSec { get; init; } = 2.4;
        public double FadeSec { get; init; } = 0.5;
        public double SettleScale { get; init; } = 1.0;
        public bool SkipCapture { get; init; }
        public bool Headed { get; init; }
        public string? Ffmpeg { get; init; }

        public static Options Parse(string[] args)
        {
            var o = new Options();

            for (var i = 0; i < args.Length; i++)
            {
                string Next(string name)
                {
                    if (i + 1 >= args.Length) throw new ArgumentException($"нужно значение после {name}");
                    return args[++i];
                }

                switch (args[i])
                {
                    case "--out": o = o with { Out = Next("--out") }; break;
                    case "--frames-dir": o = o with { FramesDir = Next("--frames-dir") }; break;
                    case "--width": o = o with { Width = int.Parse(Next("--width"), inv) }; break;
                    case "--fps": o = o with { Fps = int.Parse(Next("--fps"), inv) }; break;
                    case "--hold": o = o with { HoldSec = double.Parse(Next("--hold"), inv) }; break;
                    case "--fade": o = o with { FadeSec = double.Parse(Next("--fade"), inv) }; break;
                    case "--settle-scale": o = o with { SettleScale = double.Parse(Next("--settle-scale"), inv) }; break;
                    case "--ffmpeg": o = o with { Ffmpeg = Next("--ffmpeg") }; break;
                    case "--skip-capture": o = o with { SkipCapture = true }; break;
                    case "--headed": o = o with { Headed = true }; break;
                    case "--help":
                    case "-h":
                        PrintUsage();
                        Environment.Exit(0);
                        break;
                    default:
                        throw new ArgumentException($"неизвестный аргумент '{args[i]}' (--help)");
                }
            }

            return o;
        }

        private static void PrintUsage()
        {
            Console.WriteLine("""
                Mars.PreviewStudio — GIF-превью продукта для README (моки на E2E-хосте, личные данные не попадают в кадры)

                  dotnet run --project tools/Mars.PreviewStudio [-- <flags>]

                  --skip-capture         не снимать, переклеить GIF из существующих кадров
                  --out <rel|abs>        итоговый GIF (default assets/Mars_gif.gif)
                  --frames-dir <rel>     каталог кадров (default tools/Mars.PreviewStudio/frames, в .gitignore)
                  --width <px>           ширина GIF (default 1000)
                  --fps <n>              частота кадров (default 12)
                  --hold <sec>           показ кадра (default 2.4)
                  --fade <sec>           кроссфейд (default 0.5)
                  --settle-scale <k>     множитель пауз стабилизации (для медленных машин)
                  --ffmpeg <path>        путь к ffmpeg (ищется в PATH)
                  --headed               показать браузер при снятии

                Требуется Docker Desktop (Testcontainers-Postgres фикстуры).
                """);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Mars.slnx")))
            dir = dir.Parent;

        return dir?.FullName
            ?? throw new InvalidOperationException("Корень solution (Mars.slnx) не найден выше " + AppContext.BaseDirectory);
    }

    private static bool IsDockerAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo("docker", "info --format {{.ServerVersion}}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var process = Process.Start(psi)!;
            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static int GetFreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string? FindOnPath(string exe)
    {
        var paths = Environment.GetEnvironmentVariable("PATH")?.Split(Path.PathSeparator) ?? [];
        var suffixes = OperatingSystem.IsWindows() ? new[] { ".exe", ".cmd", "" } : new[] { "" };

        foreach (var dir in paths)
        foreach (var suffix in suffixes)
        {
            var candidate = Path.Combine(dir.Trim(), exe + suffix);
            if (File.Exists(candidate)) return candidate;
        }

        return null;
    }
}
