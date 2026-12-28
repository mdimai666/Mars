using Mars.Cms.Abstractions.Services;
using Mars.Data.Entities;
using Mars.Integration.Tests.Common;
using Mars.Test.Common.Constants;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Benchmarks.DatabaseQuery;

internal static class ProductDataset
{
    public const int Seed = 1729;
    public const int FieldCount = 20;
    private const int BatchSize = 5000;
    internal static readonly Guid ProductTypeId = new("a2000000-0000-0000-0000-000000000001");
    internal static readonly Guid ManufacturerTypeId = new("a2000000-0000-0000-0000-000000000002");
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    public static async Task PopulateAsync(ApplicationFixture fixture, int count)
    {
        await using var db = fixture.DbFixture.DbContext;
        db.Database.SetCommandTimeout(TimeSpan.FromMinutes(2));
        var product = new PostTypeEntity
        {
            Id = ProductTypeId, TypeName = "product", Title = "Product", CreatedAt = Epoch,
            MetaFields = Enumerable.Range(1, FieldCount).Select(CreateField).ToList(),
        };
        db.PostTypes.Add(product);
        db.PostTypes.Add(new PostTypeEntity
        {
            Id = ManufacturerTypeId, TypeName = "manufacturer", Title = "Manufacturer", CreatedAt = Epoch,
        });
        for (var i = 1; i <= 100; i++)
        {
            db.Posts.Add(new PostEntity
            {
                Id = Guid.Parse($"a2000001-0000-0000-0000-{i:D12}"),
                PostTypeId = ManufacturerTypeId,
                UserId = UserConstants.TestUserId,
                Title = $"Manufacturer {i:D3}",
                Slug = $"manufacturer-{i:D3}",
                CreatedAt = Epoch.AddSeconds(i),
            });
        }
        await db.SaveChangesAsync();

        // Ограничиваем размер транзакции и очереди проверок FK. БД одноразовая.
        for (var start = 1; start <= count; start += BatchSize)
        {
            var end = Math.Min(count, start + BatchSize - 1);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO cms.posts (id, post_type_id, user_id, title, slug, tags, lang_code, created_at)
                SELECT ('a2000002-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid,
                       {ProductTypeId}, {UserConstants.TestUserId},
                       'Product ' || lpad(n::text, 6, '0'), 'product-' || lpad(n::text, 6, '0'),
                       ARRAY[]::varchar[], 'en', {Epoch} + n * interval '1 second'
                FROM generate_series({start}, {end}) AS n;

                INSERT INTO cms.post_meta_values
                    (id, post_id, meta_field_id, type, "index", variants_ids, created_at,
                     "decimal", model_id, string_short, "int")
                SELECT ('a2000003-0000-0000-' || lpad(f."order"::text, 4, '0') || '-' || lpad(n::text, 12, '0'))::uuid,
                       ('a2000002-0000-0000-0000-' || lpad(n::text, 12, '0'))::uuid,
                       f.id, f.type, 0, ARRAY[]::uuid[], {Epoch} + n * interval '1 second',
                       CASE WHEN f.key = 'price' THEN (n * 37 + {Seed}) % 1000 END,
                       CASE WHEN f.key = 'manufacturer' THEN
                           ('a2000001-0000-0000-0000-' || lpad(((n * 13 + n / 100 + {Seed}) % 100 + 1)::text, 12, '0'))::uuid END,
                       CASE WHEN f.key = 'sku' THEN 'SKU-' || lpad(n::text, 6, '0') END,
                       CASE WHEN f."order" > 3 THEN (n * f."order" + {Seed}) % 10000 END
                FROM generate_series({start}, {end}) AS n
                CROSS JOIN public.meta_fields f
                WHERE f.post_type_id = {ProductTypeId} AND (f.key <> 'price' OR n % 10 <> 0);
                """);
        }

        await db.Database.ExecuteSqlRawAsync("ANALYZE cms.posts; ANALYZE public.meta_fields; ANALYZE cms.post_meta_values;");
        fixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();
    }

    private static MetaFieldEntity CreateField(int index)
    {
        var (key, type) = index switch
        {
            1 => ("price", EMetaFieldType.Decimal),
            2 => ("manufacturer", EMetaFieldType.Relation),
            3 => ("sku", EMetaFieldType.String),
            _ => ($"spec_{index - 3:D2}", EMetaFieldType.Int),
        };
        return new MetaFieldEntity
        {
            Id = FieldId(index),
            CreatedAt = Epoch,
            Order = index,
            Key = key,
            Title = key,
            Type = type,
            ModelName = type == EMetaFieldType.Relation ? "Post.manufacturer" : null,
            IsNullable = key == "price",
        };
    }

    internal static Guid FieldId(int index) => Guid.Parse($"a2000004-0000-0000-0000-{index:D12}");
}
