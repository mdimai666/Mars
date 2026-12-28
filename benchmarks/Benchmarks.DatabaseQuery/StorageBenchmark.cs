using System.Diagnostics;
using System.Globalization;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Integration.Tests.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Benchmarks.DatabaseQuery;

internal static class StorageBenchmark
{
    internal enum Storage { EfEav, SqlEav, SqlTables, SqlJsonb }

    internal const int ColdRuns = 10;
    private const int UpdateCount = 1000;
    private const int PageSize = 20;
    private const int MinPrice = 200;
    private const int MaxPrice = 499;

    public static async Task PrepareAsync(string connectionString, string output)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();

        // The generated identifiers come from the fixed A2 fixture definition.
        var specs = Enumerable.Range(1, ProductDataset.FieldCount - 3).Select(index => $"spec_{index:D2}").ToArray();
        var specColumns = string.Join(",\n", specs.Select(name => $"{name} integer"));
        var specValues = string.Join(",\n", specs.Select(name => $"max(v.int) FILTER (WHERE f.key = '{name}')"));
        var sql = $"""
            CREATE SCHEMA content;
            CREATE TABLE content.manufacturer (post_id uuid PRIMARY KEY REFERENCES cms.posts(id));
            INSERT INTO content.manufacturer
                SELECT id FROM cms.posts WHERE post_type_id = @manufacturer_type;
            CREATE TABLE content.product (
                post_id uuid PRIMARY KEY REFERENCES cms.posts(id),
                price numeric,
                manufacturer_id uuid REFERENCES content.manufacturer(post_id),
                sku text,
                {specColumns}
            );
            INSERT INTO content.product
            SELECT v.post_id,
                   max(v.decimal) FILTER (WHERE f.key = 'price'),
                   (array_agg(v.model_id) FILTER (WHERE f.key = 'manufacturer'))[1],
                   max(v.string_short) FILTER (WHERE f.key = 'sku'),
                   {specValues}
            FROM cms.post_meta_values v JOIN public.meta_fields f ON f.id = v.meta_field_id
            WHERE f.post_type_id = @product_type
            GROUP BY v.post_id;

            CREATE TABLE content.product_jsonb (
                post_id uuid PRIMARY KEY REFERENCES cms.posts(id),
                data jsonb NOT NULL
            );
            INSERT INTO content.product_jsonb
            SELECT post_id, jsonb_strip_nulls(to_jsonb(product) - 'post_id') FROM content.product AS product;

            ANALYZE content.manufacturer;
            ANALYZE content.product;
            ANALYZE content.product_jsonb;
            """;
        await using var seed = new NpgsqlCommand(sql, connection) { CommandTimeout = 120 };
        seed.Parameters.AddWithValue("product_type", ProductDataset.ProductTypeId);
        seed.Parameters.AddWithValue("manufacturer_type", ProductDataset.ManufacturerTypeId);
        await seed.ExecuteNonQueryAsync();

        await using var size = new NpgsqlCommand("""
            SELECT name, pg_table_size(name::regclass), pg_indexes_size(name::regclass)
            FROM unnest(ARRAY['cms.posts', 'cms.post_meta_values', 'content.manufacturer',
                            'content.product', 'content.product_jsonb']) AS name
            """, connection);
        await using var reader = await size.ExecuteReaderAsync();
        using var writer = new StreamWriter(Path.Combine(output, "sizes.csv"));
        writer.WriteLine("relation,table_bytes,index_bytes");
        while (await reader.ReadAsync())
            writer.WriteLine(FormattableString.Invariant($"{reader.GetString(0)},{reader.GetInt64(1)},{reader.GetInt64(2)}"));
    }

    public static async Task<IActionResult> QueryAsync(NpgsqlDataSource source, Storage storage, GridProbe.Sample sample,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        return new ObjectResult(await ReadPageAsync(connection, storage, sample, cancellationToken));
    }

    private static async Task<ListDataResult<PostListItemResponse>> ReadPageAsync(NpgsqlConnection connection,
        Storage storage, GridProbe.Sample sample, CancellationToken cancellationToken)
    {
        var range = sample.Scenario.StartsWith("range", StringComparison.Ordinal);
        var columns = sample.Scenario.EndsWith("columns", StringComparison.Ordinal);
        // Only the price predicate needs extension data before counting and paging by title.
        var (extension, filter) = !range ? ("", "") : storage switch
        {
            Storage.SqlEav => ("", """
                AND p.id IN (SELECT post_id FROM cms.post_meta_values WHERE meta_field_id = @price_id AND decimal >= @min GROUP BY post_id)
                AND p.id IN (SELECT post_id FROM cms.post_meta_values WHERE meta_field_id = @price_id AND decimal <= @max GROUP BY post_id)
                """),
            Storage.SqlTables => ("JOIN content.product data ON data.post_id = p.id", "AND data.price BETWEEN @min AND @max"),
            Storage.SqlJsonb => ("JOIN content.product_jsonb data ON data.post_id = p.id", "AND (data.data ->> 'price')::numeric BETWEEN @min AND @max"),
            _ => throw new ArgumentOutOfRangeException(nameof(storage)),
        };
        var (metaColumns, metaJoins) = !columns ? ("", "") : storage switch
        {
            Storage.SqlEav => (", price.decimal, sku.string_short, manufacturer.title", """
                LEFT JOIN cms.post_meta_values price ON price.post_id = page.id AND price.meta_field_id = @price_id
                LEFT JOIN cms.post_meta_values sku ON sku.post_id = page.id AND sku.meta_field_id = @sku_id
                LEFT JOIN cms.post_meta_values maker ON maker.post_id = page.id AND maker.meta_field_id = @manufacturer_id
                LEFT JOIN cms.posts manufacturer ON manufacturer.id = maker.model_id
                """),
            Storage.SqlTables => (", meta.price, meta.sku, manufacturer.title", """
                LEFT JOIN content.product meta ON meta.post_id = page.id
                LEFT JOIN cms.posts manufacturer ON manufacturer.id = meta.manufacturer_id
                """),
            Storage.SqlJsonb => (", (meta.data ->> 'price')::numeric, meta.data ->> 'sku', manufacturer.title", """
                LEFT JOIN content.product_jsonb meta ON meta.post_id = page.id
                LEFT JOIN cms.posts manufacturer ON manufacturer.id = (meta.data ->> 'manufacturer_id')::uuid
                """),
            _ => throw new ArgumentOutOfRangeException(nameof(storage)),
        };
        var sql = $"""
            WITH matching AS NOT MATERIALIZED (
                SELECT p.id, p.created_at, p.title, p.slug, p.tags, p.user_id
                FROM cms.posts p {extension}
                WHERE p.post_type_id = @product_type {filter}
            ), page AS (
                SELECT * FROM matching ORDER BY title LIMIT @take
            )
            SELECT totals.total, page.id, page.created_at, page.title, page.slug, page.tags,
                   u.id, u.user_name, u.last_name || ' ' || u.first_name {metaColumns}
            FROM (SELECT count(*)::int AS total FROM matching) totals
            LEFT JOIN page ON TRUE
            LEFT JOIN core.users u ON u.id = page.user_id
            {metaJoins}
            ORDER BY page.title
            """;

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("product_type", ProductDataset.ProductTypeId);
        command.Parameters.AddWithValue("take", PageSize);
        if (range)
        {
            command.Parameters.AddWithValue("min", MinPrice);
            command.Parameters.AddWithValue("max", MaxPrice);
        }
        if (storage == Storage.SqlEav && (range || columns))
            command.Parameters.AddWithValue("price_id", ProductDataset.FieldId(1));
        if (storage == Storage.SqlEav && columns)
        {
            command.Parameters.AddWithValue("manufacturer_id", ProductDataset.FieldId(2));
            command.Parameters.AddWithValue("sku_id", ProductDataset.FieldId(3));
        }

        var start = Stopwatch.GetTimestamp();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        sample.RecordCommand(command, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        var items = new List<PostListItemResponse>(PageSize);
        await reader.ReadAsync(cancellationToken);
        var total = reader.GetInt32(0);
        do
        {
            if (reader.IsDBNull(1)) break;
            items.Add(new PostListItemResponse
            {
                Id = reader.GetGuid(1), CreatedAt = reader.GetFieldValue<DateTimeOffset>(2),
                Title = reader.GetString(3), Slug = reader.GetString(4), Tags = reader.GetFieldValue<string[]>(5),
                Type = "product", Status = null, Categories = [],
                Author = new PostAuthorResponse
                {
                    Id = reader.GetGuid(6), UserName = NullableString(7), DisplayName = reader.GetString(8),
                },
                MetaColumns = columns ? new Dictionary<string, string?>
                {
                    ["price"] = reader.IsDBNull(9) ? null : reader.GetDecimal(9).ToString(CultureInfo.InvariantCulture),
                    ["sku"] = NullableString(10),
                    ["manufacturer"] = NullableString(11),
                } : null,
            });
        } while (await reader.ReadAsync(cancellationToken));
        return new ListDataResult<PostListItemResponse>(items, total > items.Count, total);

        string? NullableString(int index) => reader.IsDBNull(index) ? null : reader.GetString(index);
    }

    public static async Task VerifyMissingExtensionAsync(string connectionString, int count)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var baseline = await ReadAsync(Storage.SqlEav, "base");
        var filtered = await ReadAsync(Storage.SqlEav, "range");
        var ids = baseline.Items.Select(item => item.Id).ToArray();
        var id = filtered.Items.First(item => ids.Contains(item.Id)).Id;
        await using var delete = new NpgsqlCommand("""
            DELETE FROM content.product WHERE post_id = @id;
            DELETE FROM content.product_jsonb WHERE post_id = @id;
            """, connection, transaction);
        delete.Parameters.AddWithValue("id", id);
        if (await delete.ExecuteNonQueryAsync() != 2)
            throw new InvalidOperationException("Expected both product extensions.");

        foreach (var storage in new[] { Storage.SqlTables, Storage.SqlJsonb })
        {
            var page = await ReadAsync(storage, "base");
            var columns = await ReadAsync(storage, "columns");
            var range = await ReadAsync(storage, "range-columns");
            if (page.TotalCount != count || columns.TotalCount != count
                || !ids.SequenceEqual(page.Items.Select(item => item.Id))
                || !ids.SequenceEqual(columns.Items.Select(item => item.Id))
                || columns.Items.Single(item => item.Id == id).MetaColumns is not { Count: 3 } values
                || values.Values.Any(value => value != null)
                || range.TotalCount != filtered.TotalCount - 1 || range.Items.Any(item => item.Id == id))
                throw new InvalidOperationException($"{storage}: unexpected result for a post without an extension.");
        }
        await transaction.RollbackAsync();

        Task<ListDataResult<PostListItemResponse>> ReadAsync(Storage storage, string scenario)
            => ReadPageAsync(connection, storage, new GridProbe.Sample(scenario, false), CancellationToken.None);
    }

    public static async Task MeasureWritesAsync(IDatabaseFixture fixture, string output)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var ids = new NpgsqlCommand("""
            SELECT array_agg(id), array_agg(post_id)
            FROM (SELECT id, post_id FROM cms.post_meta_values WHERE meta_field_id = @price_id AND decimal IS NOT NULL
                  ORDER BY id LIMIT @count) AS prices
            """, connection);
        ids.Parameters.AddWithValue("price_id", ProductDataset.FieldId(1));
        ids.Parameters.AddWithValue("count", UpdateCount);
        Guid[] eavIds;
        Guid[] postIds;
        await using (var reader = await ids.ExecuteReaderAsync())
        {
            await reader.ReadAsync();
            eavIds = reader.GetFieldValue<Guid[]>(0);
            postIds = reader.GetFieldValue<Guid[]>(1);
        }

        const string updateEav = "UPDATE cms.post_meta_values SET decimal = decimal + 1 WHERE id = ANY (@ids)";
        (Storage Name, string Sql, Guid[] Ids)[] variants =
        [
            (Storage.EfEav, updateEav, eavIds),
            (Storage.SqlEav, updateEav, eavIds),
            (Storage.SqlTables, "UPDATE content.product SET price = price + 1 WHERE post_id = ANY (@ids)", postIds),
            (Storage.SqlJsonb, """
                UPDATE content.product_jsonb SET data = jsonb_set(data, '{price}', to_jsonb((data ->> 'price')::numeric + 1))
                WHERE post_id = ANY (@ids)
                """, postIds),
        ];
        using var writer = new StreamWriter(Path.Combine(output, "writes.csv"));
        writer.WriteLine("storage,run,update_ms");
        await using var transaction = await connection.BeginTransactionAsync();
        await using var context = fixture.DbContext;
        context.Database.SetDbConnection(connection);
        await context.Database.UseTransactionAsync(transaction);
        for (var round = 0; round < 45; round++)
        {
            for (var index = 0; index < variants.Length; index++)
            {
                var (name, sql, keys) = variants[(round + index) % variants.Length];
                await transaction.SaveAsync("before_update");
                await using var update = new NpgsqlCommand(sql, connection, transaction);
                update.Parameters.AddWithValue("ids", keys);
                var start = Stopwatch.GetTimestamp();
                var changed = name == Storage.EfEav
                    ? await context.Database.ExecuteSqlRawAsync(sql, update.Parameters["ids"].Clone())
                    : await update.ExecuteNonQueryAsync();
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (changed != UpdateCount) throw new InvalidOperationException($"{name} updated {changed} prices.");
                if (round >= 5) writer.WriteLine(FormattableString.Invariant($"{name},{round - 4},{elapsed:F4}"));
                await transaction.RollbackAsync("before_update");
                await transaction.ReleaseAsync("before_update");
            }
        }
        await transaction.RollbackAsync();
    }
}
