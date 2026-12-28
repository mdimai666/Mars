using BenchmarkDotNet.Running;
using Benchmarks.DatabaseQuery;
using Mars.Integration.Tests.Common;

if (args is ["--model"])
{
    GridComparison.MeasureModel();
    return 0;
}

if (args is ["--grid-worker", var size, var run])
{
    await GridBenchmark.WorkerAsync(int.Parse(size), int.Parse(run));
    return 0;
}

if (args is ["--storage-worker", var storageSize, var storageRun, var storage])
{
    await GridBenchmark.WorkerAsync(int.Parse(storageSize), int.Parse(storageRun), Enum.Parse<StorageBenchmark.Storage>(storage));
    return 0;
}

if (args is not ([] or ["--verify-data" or "--products" or "--grid" or "--compare" or "--storage", "10000" or "100000"]))
{
    Console.Error.WriteLine("Usage: Benchmarks.DatabaseQuery [--model | (--verify-data|--products|--grid|--compare|--storage) (10000|100000)]");
    return 1;
}

var count = args.Length == 0 ? 10_000 : int.Parse(args[1]);
// DatabaseFixture читает appsettings.json относительно рабочего каталога.
Directory.SetCurrentDirectory(AppContext.BaseDirectory);
await using var fixture = new ApplicationFixture();
await fixture.InitializeAsync();
await fixture.DbFixture.Reset();
await fixture.Seed();
fixture.ResetMocks();
await ProductDataset.PopulateAsync(fixture, count);
if (args is ["--compare", _])
{
    await GridComparison.RunAsync(fixture, count);
    return 0;
}
if (args is ["--grid", _])
{
    await GridBenchmark.RunAsync(fixture.DbFixture.ConnectionString, count);
    return 0;
}
if (args is ["--storage", _])
{
    await GridBenchmark.RunStorageAsync(fixture.DbFixture, count);
    return 0;
}

// Все методы InProcess используют одну подготовленную БД. Повторный Setup не создаёт пользователей.
DatabaseQueryBenchmarkRun.AppFixture = fixture;
if (args is ["--verify-data", _])
{
    await ProductDatasetCheck.VerifyAsync(fixture, count);
    return 0;
}

var summary = BenchmarkRunner.Run<DatabaseQueryBenchmarkRun>();
return summary.Reports.Length == 0 || summary.Reports.Any(report => !report.Success) ? 1 : 0;
