using System.Diagnostics;
using System.Globalization;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.PostgreSQL;
using Mars.Integration.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace Benchmarks.DatabaseQuery;

// Сравнение частей запроса A3 в одной временной БД, без HTTP и холодного старта.
internal static class GridComparison
{
    private enum Shape { Split, Single, CategoryIds, Projection, CombinedBounds, GroupedIds }

    // Только инициализация EF и первое обращение к модели. Соединение не открывается.
    public static void MeasureModel()
    {
        var factory = new MarsDbContextPostgreSQLFactory(new()
        {
            ProviderName = Mars.Data.Constants.DatabaseProviderConstants.PostgreSQL,
            ConnectionString = "Host=localhost;Database=benchmark",
        });
        for (var i = 0; i < 2; i++)
        {
            var start = Stopwatch.GetTimestamp();
            using var db = factory.CreateInstance();
            _ = db.Model;
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Console.WriteLine(FormattableString.Invariant($"EF context and model, run={i + 1}: {elapsed:F2} ms"));
        }
    }

    public static async Task RunAsync(ApplicationFixture fixture, int count)
    {
        await using var db = fixture.DbFixture.DbContext;
        db.Database.SetCommandTimeout(120);
        var fields = await db.MetaFields.Where(f => f.PostType!.TypeName == "product")
            .OrderBy(f => f.Order).Select(f => f.Id).ToArrayAsync();
        var price = fields[0];
        await CompareGroupingAsync(db, fields);

        // Экспериментальные индексы существуют только внутри откатываемой транзакции стенда.
        await using var transaction = await db.Database.BeginTransactionAsync();
        foreach (var variant in new[] { "none", "value-first", "post-first" })
        {
            if (variant == "value-first")
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE INDEX a4_price ON cms.post_meta_values (meta_field_id, "decimal", post_id)
                    WHERE "decimal" IS NOT NULL
                    """);
            if (variant == "post-first")
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE INDEX a4_price ON cms.post_meta_values (meta_field_id, post_id, "decimal")
                    WHERE "decimal" IS NOT NULL
                    """);
            if (variant != "none")
            {
                var bytes = await db.Database.SqlQueryRaw<long>("""SELECT pg_relation_size('a4_price') AS "Value" """).SingleAsync();
                Console.WriteLine($"index={variant} bytes={bytes}");
            }

            foreach (var filtered in new[] { true, false })
            {
                if (!filtered && variant != "none") continue;
                var shapes = Enum.GetValues<Shape>().Where(s => filtered || s is not (Shape.CombinedBounds or Shape.GroupedIds)).ToArray();
                var samples = shapes.ToDictionary(s => s, _ => new List<double>());
                Guid[]? expected = null;
                for (var round = 0; round < 10; round++)
                {
                    for (var i = 0; i < shapes.Length; i++)
                    {
                        var shape = shapes[(round + i) % shapes.Length];
                        var start = Stopwatch.GetTimestamp();
                        var (ids, total) = await PageAsync(db, price, shape, filtered);
                        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        expected ??= ids;
                        if (ids.Length != 21 || !ids.SequenceEqual(expected) || total != (filtered ? count * 27 / 100 : count))
                            throw new InvalidOperationException($"Unexpected rows for {shape}");
                        if (round >= 2) samples[shape].Add(elapsed);
                    }
                }
                foreach (var (shape, times) in samples)
                    Print($"{variant} {(filtered ? "range" : "base")} {shape}", times);
            }
            await MeasureWriteAsync(db, price, variant);
            if (variant != "none") await db.Database.ExecuteSqlRawAsync("DROP INDEX cms.a4_price");
        }
        await transaction.RollbackAsync();
    }

    private static async Task<(Guid[] Ids, int Total)> PageAsync(MarsDbContext db, Guid price, Shape shape, bool filtered)
    {
        var query = db.Posts.AsNoTracking()
            .Include(p => p.PostType).Include(p => p.PostStatus).Include(p => p.User)
            .Where(p => p.PostType!.TypeName == "product");
        if (shape == Shape.GroupedIds)
        {
            var prices = db.PostMetaValues.Where(v => v.MetaFieldId == price && v.Decimal != null);
            query = query.Where(p => prices.Where(v => v.Decimal >= 200).GroupBy(v => v.PostId).Select(g => g.Key).Contains(p.Id))
                         .Where(p => prices.Where(v => v.Decimal <= 499).GroupBy(v => v.PostId).Select(g => g.Key).Contains(p.Id));
        }
        else if (filtered)
        {
            query = shape == Shape.CombinedBounds
                ? query.Where(p => p.MetaValues!.Any(v => v.MetaFieldId == price && v.Decimal >= 200 && v.Decimal <= 499))
                : query.Where(p => p.MetaValues!.Any(v => v.MetaFieldId == price && v.Decimal >= 200))
                       .Where(p => p.MetaValues!.Any(v => v.MetaFieldId == price && v.Decimal <= 499));
        }

        var page = query.OrderBy(p => p.Title).Take(21);
        Guid[] ids;
        if (shape == Shape.Projection)
        {
            var rows = await page.AsSplitQuery().Select(p => new PostSummary
            {
                Id = p.Id, Title = p.Title, Slug = p.Slug, Type = p.PostType!.TypeName,
                CreatedAt = p.CreatedAt, ModifiedAt = p.ModifiedAt, Tags = p.Tags,
                Author = new PostAuthor
                {
                    Id = p.User!.Id, UserName = p.User.UserName,
                    DisplayName = p.User.LastName + " " + p.User.FirstName,
                },
                Status = Status(p.PostType.EnabledFeatures, p.PostStatus!.Slug, p.PostStatus.Title),
                Categories = p.Categories!.Select(c => new PostCategorySummary
                {
                    Id = c.Id, Title = c.Title, Slug = c.Slug, Tags = c.Tags, CreatedAt = c.CreatedAt,
                    ModifiedAt = c.ModifiedAt, Path = c.Path, SlugPath = c.SlugPath, PathIds = c.PathIds,
                    LevelsCount = c.LevelsCount,
                }).ToList(),
            }).ToListAsync();
            ids = rows.Select(p => p.Id).ToArray();
        }
        else if (shape == Shape.CategoryIds)
        {
            ids = (await page.ToListAsync()).Select(p => p.Id).ToArray();
            await db.Set<PostPostCategoriesEntity>().AsNoTracking().Where(c => ids.Contains(c.PostId))
                .Include(c => c.PostCategory).ToListAsync();
        }
        else
        {
            var withCategories = page.Include(p => p.Categories);
            var rows = await (shape == Shape.Single ? withCategories.AsSingleQuery() : withCategories.AsSplitQuery()).ToListAsync();
            ids = rows.Select(p => p.Id).ToArray();
        }
        return (ids, await query.CountAsync());
    }

    private static KeyValuePair<string, string>? Status(List<string> features, string? slug, string? title)
        => features.Contains(PostTypeConstants.Features.Status) && slug != null ? new(slug, title!) : null;

    private static async Task MeasureWriteAsync(MarsDbContext db, Guid price, string variant)
    {
        var transaction = db.Database.CurrentTransaction!;
        var ids = await db.PostMetaValues.Where(v => v.MetaFieldId == price && v.Decimal != null)
            .OrderBy(v => v.Id).Take(1000).Select(v => v.Id).ToArrayAsync();
        var times = new List<double>();
        for (var i = 0; i < 9; i++)
        {
            await transaction.CreateSavepointAsync("before_update");
            var start = Stopwatch.GetTimestamp();
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE cms.post_meta_values SET "decimal" = "decimal" + 1
                WHERE id = ANY ({ids})
                """);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (changed != 1000) throw new InvalidOperationException("Expected 1000 prices.");
            if (i > 0) times.Add(elapsed);
            await transaction.RollbackToSavepointAsync("before_update");
            await transaction.ReleaseSavepointAsync("before_update");
        }
        Print($"{variant} update-1000", times);
    }

    private static async Task CompareGroupingAsync(MarsDbContext db, Guid[] fields)
    {
        var posts = await db.Posts.Where(p => p.PostType!.TypeName == "product")
            .OrderBy(p => p.Title).Take(20).Select(p => p.Id).ToArrayAsync();
        foreach (var keys in new[] { fields, fields.Take(3).ToArray() })
        {
            var values = await db.PostMetaValues.AsNoTracking()
                .Where(v => posts.Contains(v.PostId) && keys.Contains(v.MetaFieldId))
                .OrderBy(v => v.Index).ToListAsync();
            foreach (var lookup in new[] { false, true })
            {
                var times = new List<double>();
                for (var round = 0; round < 18; round++)
                {
                    var start = Stopwatch.GetTimestamp();
                    for (var i = 0; i < 100; i++)
                    {
                        var groups = lookup ? values.ToLookup(v => (v.PostId, v.MetaFieldId)) : null;
                        var matches = 0;
                        foreach (var post in posts)
                            foreach (var field in keys)
                                matches += (groups == null
                                    ? values.Where(v => v.PostId == post && v.MetaFieldId == field)
                                    : groups[(post, field)]).ToList().Count;
                        if (matches != values.Count) throw new InvalidOperationException("Missing field values.");
                    }
                    if (round >= 10) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds / 100);
                }
                Print($"fields={keys.Length} lookup={lookup}", times);
            }
        }
    }

    private static void Print(string name, List<double> times)
        => Console.WriteLine($"A4 {name}: {string.Join(" ", times.Select(t => t.ToString("F4", CultureInfo.InvariantCulture)))}");
}
