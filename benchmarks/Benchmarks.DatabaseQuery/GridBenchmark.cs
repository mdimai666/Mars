using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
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
using Npgsql;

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
        InitializeSamples(output);

        // Не переносим прогрев CLR, пула соединений и кешей Mars между холодными запусками.
        for (var run = 1; run <= 20; run++)
        {
            await RunWorkerAsync(connection, "--grid-worker", count.ToString(), run.ToString());
        }
        GridReport.Summarize(output);
    }

    public static async Task RunStorageAsync(IDatabaseFixture fixture, int count)
    {
        var connection = fixture.ConnectionString;
        var root = StorageOutput(count);
        Directory.CreateDirectory(root);
        await StorageBenchmark.PrepareAsync(connection, root);
        await GridReport.WriteDatabaseInfoAsync(connection, root);
        var variants = Enum.GetValues<StorageBenchmark.Storage>();
        foreach (var variant in variants)
        {
            var output = Path.Combine(root, variant.ToString());
            Directory.CreateDirectory(output);
            InitializeSamples(output);
        }

        for (var run = 1; run <= StorageBenchmark.ColdRuns; run++)
        {
            for (var index = 0; index < variants.Length; index++)
            {
                var variant = variants[(run - 1 + index) % variants.Length];
                await RunWorkerAsync(connection, "--storage-worker", count.ToString(), run.ToString(), variant.ToString());
            }
        }

        foreach (var name in Cases)
        {
            var baseline = JsonNode.Parse(await File.ReadAllTextAsync(ResponseFile(StorageBenchmark.Storage.EfEav)));
            foreach (var variant in variants)
            {
                var response = JsonNode.Parse(await File.ReadAllTextAsync(ResponseFile(variant)));
                if (!JsonNode.DeepEquals(baseline, response))
                    throw new InvalidOperationException($"{variant} response differs from EF/EAV for {name}.");
            }
            foreach (var variant in variants) File.Delete(ResponseFile(variant));

            string ResponseFile(StorageBenchmark.Storage variant) => Path.Combine(root, variant.ToString(), $"{name}.json");
        }

        await StorageBenchmark.MeasureWritesAsync(fixture, root);
        await StorageBenchmark.VerifyMissingExtensionAsync(connection, count);
        foreach (var variant in variants) GridReport.Summarize(Path.Combine(root, variant.ToString()));
    }

    private static string StorageOutput(int count) => SolutionPathHelper.Resolve("benchmarks", "Benchmarks.DatabaseQuery", "b5", count.ToString());

    private static void InitializeSamples(string output) => File.WriteAllText(Path.Combine(output, "samples.csv"),
        "case,run,commands,sql_ms,action_other_ms,result_ms,http_ms,start_ms,ready_mib,first_mib,working_mib\n");

    private static async Task RunWorkerAsync(string connection, params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { typeof(GridBenchmark).Assembly.Location },
            Environment = { [ConnectionVariable] = connection, ["ASPNETCORE_ENVIRONMENT"] = "Test" },
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Console.Write(await standardOutput);
        Console.Error.Write(await standardError);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Grid worker {string.Join(' ', args)} exited with code {process.ExitCode}.");
    }

    public static async Task WorkerAsync(int count, int run, StorageBenchmark.Storage? storage = null)
    {
        var connection = Environment.GetEnvironmentVariable(ConnectionVariable)
            ?? throw new InvalidOperationException("Use --grid from the parent process.");
        var output = storage is { } variant ? Path.Combine(StorageOutput(count), variant.ToString())
            : SolutionPathHelper.Resolve("benchmarks", "Benchmarks.DatabaseQuery", "results", count.ToString());
        var start = Stopwatch.GetTimestamp();
        await using var source = storage is not (null or StorageBenchmark.Storage.EfEav)
            ? NpgsqlDataSource.Create(connection) : null;
        using var probe = new GridProbe(source is null ? null
            : (sample, cancellationToken) => StorageBenchmark.QueryAsync(source, storage!.Value, sample, cancellationToken));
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
        if (run == (storage is null ? 20 : StorageBenchmark.ColdRuns))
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
                if (storage is not null)
                    await File.WriteAllBytesAsync(Path.Combine(output, $"{name}.json"), sample.Response!);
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
        var sample = probe.Pending = new GridProbe.Sample(name, capture);
        var start = Stopwatch.GetTimestamp();
        var bytes = await client.GetByteArrayAsync(url);
        if (capture) sample.Response = bytes;
        sample.HttpMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        await sample.Finished.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var page = JsonSerializer.Deserialize<ListDataResult<PostListItemResponse>>(bytes, JsonSerializerOptions.Web)!;
        if (page.TotalCount != (range ? count * 27 / 100 : count) || page.Items.Count != 20
            || !page.HasMoreData || sample.Count == 0 || page.Items.Any(p => columns ? p.MetaColumns?.Count != 3 : p.MetaColumns != null))
            throw new InvalidOperationException($"{name}: total={page.TotalCount}, items={page.Items.Count}, SQL={sample.Count}.");
        return sample;
    }
}
