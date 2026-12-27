using BenchmarkDotNet.Attributes;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Integration.Tests.Common;
using Mars.QueryLang.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Benchmarks.DatabaseQuery;

[KeepBenchmarkFiles]
[InProcess]
[MemoryDiagnoser]
public class DatabaseQueryBenchmarkRun
{
    internal static ApplicationFixture AppFixture { get; set; } = null!;

    [GlobalSetup]
    public void Setup()
    {
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().TryUpdateMetaModelMtoRuntimeCompiledTypes();
    }

    [Benchmark(Baseline = true)]
    public Task Query() => ReadProductsAsync(track: true);

    [Benchmark]
    public Task Query_AsNoTracking() => ReadProductsAsync(track: false);

    private static async Task ReadProductsAsync(bool track)
    {
        await using var scope = AppFixture.ServiceProvider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MarsDbContext>();
        var query = db.Posts.Where(p => p.Slug.StartsWith("product-")).OrderBy(p => p.Slug).Take(20);
        var posts = await (track ? query : query.AsNoTracking()).ToListAsync();
        if (posts.Count != 20) throw new InvalidOperationException("Expected 20 products.");
    }

    [Benchmark]
    public async Task Query_DynamicQuery()
    {
        await using var scope = AppFixture.ServiceProvider.CreateAsyncScope();
        var handler = scope.ServiceProvider.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
        const string query = """Posts.Where(post.Slug.StartsWith("product-")).OrderBy(Slug).Take(20).ToList()""";
        var posts = await handler.Handle(query, new(), default);
        if (posts is not IReadOnlyCollection<PostEntity> { Count: 20 })
            throw new InvalidOperationException("Expected 20 products from QueryLang.");
    }
}
