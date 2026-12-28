using Npgsql;
using NpgsqlTypes;

namespace Mars.Integration.Tests.PostgreSql;

internal static class ProductPrototype
{
    internal static async Task CreateContentSchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string createSchema = """
            CREATE TABLE posts (
                id uuid PRIMARY KEY,
                post_type text NOT NULL,
                title text NOT NULL,
                UNIQUE (id, post_type)
            );

            CREATE SCHEMA content;

            CREATE TABLE content.manufacturer (
                post_id uuid PRIMARY KEY,
                post_type text NOT NULL DEFAULT 'manufacturer' CHECK (post_type = 'manufacturer'),
                FOREIGN KEY (post_id, post_type) REFERENCES posts (id, post_type) ON DELETE CASCADE
            );

            CREATE TABLE content.product (
                post_id uuid PRIMARY KEY,
                post_type text NOT NULL DEFAULT 'product' CHECK (post_type = 'product'),
                manufacturer_id uuid CONSTRAINT product_manufacturer_id_fkey
                    REFERENCES content.manufacturer (post_id) ON DELETE RESTRICT,
                FOREIGN KEY (post_id, post_type) REFERENCES posts (id, post_type) ON DELETE CASCADE
            );
            """;
        await using var create = new NpgsqlCommand(createSchema, connection);
        await create.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task AddPriceColumnAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var alter = new NpgsqlCommand("ALTER TABLE content.product ADD COLUMN price numeric NULL", connection);
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<(List<ProductRow> Items, int TotalCount)> ReadPageAsync(
        NpgsqlConnection connection, Guid? manufacturerId, decimal? minPrice, decimal? maxPrice,
        int skip, int take, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH matching AS NOT MATERIALIZED (
                SELECT post_id, price, manufacturer_id
                FROM content.product
                WHERE (@manufacturer_id IS NULL OR manufacturer_id = @manufacturer_id)
                  AND (@min_price IS NULL OR price >= @min_price)
                  AND (@max_price IS NULL OR price <= @max_price)
            ),
            page AS (
                SELECT post_id, price, manufacturer_id
                FROM matching
                ORDER BY price ASC NULLS LAST, post_id ASC
                LIMIT @take OFFSET @skip
            )
            SELECT totals.total_count, page.post_id, product.title, page.price, manufacturer.title
            FROM (SELECT count(*) AS total_count FROM matching) AS totals
            LEFT JOIN page ON TRUE
            LEFT JOIN posts AS product ON product.id = page.post_id
            LEFT JOIN posts AS manufacturer ON manufacturer.id = page.manufacturer_id
            ORDER BY page.price ASC NULLS LAST, page.post_id ASC
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("manufacturer_id", NpgsqlDbType.Uuid, (object?)manufacturerId ?? DBNull.Value);
        command.Parameters.AddWithValue("min_price", NpgsqlDbType.Numeric, (object?)minPrice ?? DBNull.Value);
        command.Parameters.AddWithValue("max_price", NpgsqlDbType.Numeric, (object?)maxPrice ?? DBNull.Value);
        command.Parameters.AddWithValue("skip", skip);
        command.Parameters.AddWithValue("take", take);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var totalCount = checked((int)reader.GetInt64(0));
        var items = new List<ProductRow>();
        do
        {
            // The count is available even when the requested page has no products.
            if (reader.IsDBNull(1))
                break;

            items.Add(new ProductRow(reader.GetGuid(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        } while (await reader.ReadAsync(cancellationToken));

        return (items, totalCount);
    }

    internal sealed record ProductRow(Guid Id, string Title, decimal? Price, string? Manufacturer);
}
