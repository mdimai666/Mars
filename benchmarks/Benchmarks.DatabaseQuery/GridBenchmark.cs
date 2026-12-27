using System.Diagnostics;
using System.Text.Json;
using Mars;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Identity.Abstractions.Services;
using Mars.Integration.Tests.Common;
using Mars.Server.Abstractions.Services;
using Mars.Server.Startup;
using Mars.Storage.Services;
using Mars.Test.Common.Helpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Benchmarks.DatabaseQuery;

internal static class GridBenchmark
{
    private const string ConnectionVariable = "MARS_GRID_TEST_CONNECTION";
    private const string Columns = "&MetaFields=price&MetaFields=sku&MetaFields=manufacturer";
    private const string Filter = "&Filters[0].Key=price&Filters[0].Op=gte&Filters[0].Value=200"
                                + "&Filters[1].Key=price&Filters[1].Op=lte&Filters[1].Value=499";
    private static readonly string[] Cases = ["base", "columns", "range", "range-columns"];

    public static async Task RunAsync(string connection, int count)
    {
        var output = SolutionPathHelper.Resolve("benchmarks", "Benchmarks.DatabaseQuery", "results", count.ToString());
        Directory.CreateDirectory(output);
        await GridReport.WriteDatabaseInfoAsync(connection, output);
        File.WriteAllText(Path.Combine(output, "samples.csv"),
            "case,run,commands,sql_ms,action_other_ms,result_ms,http_ms,start_ms,ready_mib,first_mib,working_mib\n");

        // Не переносим прогрев CLR, пула соединений и кешей Mars между холодными запусками.
        for (var run = 1; run <= 20; run++)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { typeof(GridBenchmark).Assembly.Location, "--grid-worker", count.ToString(), run.ToString() },
                Environment = { [ConnectionVariable] = connection, ["ASPNETCORE_ENVIRONMENT"] = "Test" },
            };
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new InvalidOperationException($"Grid worker {run} failed.");
        }
        GridReport.Summarize(output);
    }

    public static async Task WorkerAsync(int count, int run)
    {
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable)
            ?? throw new InvalidOperationException("Use --grid from the parent process.");
        var output = SolutionPathHelper.Resolve("benchmarks", "Benchmarks.DatabaseQuery", "results", count.ToString());
        using var probe = new GridProbe();
        var start = Stopwatch.GetTimestamp();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(MarsWebAppStartup).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = SolutionPathHelper.Resolve("src", "Mars.WebApp", "wwwroot"),
            EnvironmentName = "Test",
        });
        builder.Configuration["ConnectionStrings:DefaultConnection"] = connection;
        builder.Configuration["PluginCatalog:Enabled"] = "false";
        MarsWebAppStartup.ConfigureBuilder(builder, []);
        builder.Services.Replace(ServiceDescriptor.KeyedSingleton<IFileStorage, InMemoryFileStorage>("data"));
        builder.Services.Replace(ServiceDescriptor.Singleton<IKeyMaterialService, TestKeyMaterialService>());
        builder.Services.AddControllers(options => options.Filters.Add(probe));
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        await using var app = builder.Build();
        if (!app.Services.IsDatabaseStateCurrent(builder.Configuration))
            throw new InvalidOperationException("Expected a current .migration-state from the seeded fixture.");
        await MarsWebAppStartup.ConfigureApp(app, builder, []);
        app.Urls.Clear();
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        var startupMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var ready = WorkingMiB();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var first = await RequestAsync(client, probe, count, "range-columns");
        var after = WorkingMiB();
        Console.WriteLine($"Grid {count} run {run}: startup {startupMs:F1} ms, first {first.HttpMs:F1} ms");
        using var csv = new StreamWriter(Path.Combine(output, "samples.csv"), append: true);
        WriteSample("cold", run, first, after);
        if (run == 20)
        {
            for (var round = -5; round < 40; round++)
            {
                for (var i = 0; i < Cases.Length; i++)
                {
                    var name = Cases[(round + 5 + i) % Cases.Length];
                    var sample = await RequestAsync(client, probe, count, name);
                    if (round >= 0) WriteSample(name, round + 1, sample, WorkingMiB());
                }
            }

            foreach (var name in Cases)
            {
                var sample = await RequestAsync(client, probe, count, name, capture: true);
                await GridReport.ExplainAsync(connection, output, name, sample.Commands);
            }
        }
        await app.StopAsync();

        void WriteSample(string name, int number, GridProbe.Sample s, double memory)
        {
            csv.WriteLine(FormattableString.Invariant(
                $"{name},{number},{s.Count},{s.SqlMs:F4},{s.ActionMs - s.SqlMs:F4},{s.ResultMs:F4},{s.HttpMs:F4},{startupMs:F4},{ready:F2},{after:F2},{memory:F2}"));
        }
    }

    private static double WorkingMiB()
    {
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64 / 1048576d;
    }

    private static async Task<GridProbe.Sample> RequestAsync(HttpClient client, GridProbe probe, int count,
                                                            string name, bool capture = false)
    {
        var range = name.StartsWith("range", StringComparison.Ordinal);
        var columns = name.EndsWith("columns", StringComparison.Ordinal);
        var url = "/api/Post/by-type/product/list/offset?Sort=Title&Skip=0&Take=20&IncludeCategory=true"
                + (range ? Filter : "") + (columns ? Columns : "");
        var sample = probe.Pending = new GridProbe.Sample(capture);
        var start = Stopwatch.GetTimestamp();
        var bytes = await client.GetByteArrayAsync(url);
        sample.HttpMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        await sample.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var page = JsonSerializer.Deserialize<ListDataResult<PostListItemResponse>>(bytes, JsonSerializerOptions.Web)!;
        if (page.TotalCount != (range ? count * 27 / 100 : count) || page.Items.Count != 20
            || !page.HasMoreData || sample.Count == 0 || page.Items.Any(p => columns ? p.MetaColumns?.Count != 3 : p.MetaColumns != null))
            throw new InvalidOperationException($"{name}: total={page.TotalCount}, items={page.Items.Count}, SQL={sample.Count}.");
        return sample;
    }
}
