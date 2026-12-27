using System.Net.Http.Json;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Integration.Tests.Common;
using Microsoft.EntityFrameworkCore;

namespace Benchmarks.DatabaseQuery;

internal static class ProductDatasetCheck
{
    public static async Task VerifyAsync(ApplicationFixture fixture, int count)
    {
        await using var db = fixture.DbFixture.DbContext;
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        var typeId = await db.PostTypes.Where(t => t.TypeName == "product").Select(t => t.Id).SingleAsync();
        var fields = await db.MetaFields.Where(f => f.PostTypeId == typeId).ToDictionaryAsync(f => f.Key, f => f.Id);
        var products = await db.Posts.CountAsync(p => p.PostTypeId == typeId);
        var fieldIds = fields.Values.ToArray();
        var counts = await db.PostMetaValues.Where(v => fieldIds.Contains(v.MetaFieldId))
            .GroupBy(v => v.MetaFieldId)
            .Select(g => new { FieldId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.FieldId, x => x.Count);
        if (products != count || fields.Count != ProductDataset.FieldCount)
            throw new InvalidOperationException($"Got {products} products and {fields.Count} fields.");

        foreach (var (key, id) in fields)
        {
            var expected = key == "price" ? count - count / 10 : count;
            if (counts.GetValueOrDefault(id) != expected)
                throw new InvalidOperationException($"Expected {expected} values for {key}.");
        }

        var priceId = fields["price"];
        var prices = db.PostMetaValues.Where(v => v.MetaFieldId == priceId).Select(v => v.Decimal);
        if (await prices.Distinct().CountAsync() != 900 || await prices.CountAsync(p => p == 0) != count / 1000)
            throw new InvalidOperationException("Unexpected price distribution.");

        var benchmark = new DatabaseQueryBenchmarkRun();
        benchmark.Setup();
        await benchmark.Query();
        benchmark.Setup();
        await benchmark.Query_AsNoTracking();
        await benchmark.Query_DynamicQuery();

        const string url = "/api/Post/by-type/product/list/offset?Sort=Title&Take=20&MetaFields=price&MetaFields=manufacturer&MetaFields=sku";
        var client = fixture.GetClientEx();
        foreach (var skip in new[] { 0, count - 20 })
        {
            var page = await client.GetFromJsonAsync<ListDataResult<PostListItemResponse>>($"{url}&Skip={skip}");
            var hasMore = skip + 20 < count;
            if (page is null || page.TotalCount != count || page.Items.Count != 20 || page.HasMoreData != hasMore)
                throw new InvalidOperationException(
                    $"Offset {skip}: total={page?.TotalCount}, items={page?.Items.Count}, more={page?.HasMoreData}. Expected {count}, 20, {hasMore}.");

            var n = skip;
            foreach (var item in page.Items)
            {
                n++;
                var price = n % 10 == 0 ? null : ((n * 37 + ProductDataset.Seed) % 1000).ToString();
                var manufacturer = (n * 13 + n / 100 + ProductDataset.Seed) % 100 + 1;
                if (item.Id != Guid.Parse($"a2000002-0000-0000-0000-{n:D12}")
                    || item.MetaColumns is null || item.MetaColumns["price"] != price
                    || item.MetaColumns["manufacturer"] != $"Manufacturer {manufacturer:D3}"
                    || item.MetaColumns["sku"] != $"SKU-{n:D6}")
                    throw new InvalidOperationException($"Unexpected product at position {n}: {item.Id}.");
            }
            Console.WriteLine($"offset={skip} first={page.Items.First().Id} last={page.Items.Last().Id}");
        }
        Console.WriteLine($"Verified seed={ProductDataset.Seed} products={products} fields={fields.Count} values={counts.Values.Sum()}");
    }
}
