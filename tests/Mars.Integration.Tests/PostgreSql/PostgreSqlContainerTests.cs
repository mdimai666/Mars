using FluentAssertions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class PostgreSqlContainerTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgreSqlContainer = new PostgreSqlBuilder("postgres:14").Build();

    public ValueTask InitializeAsync()
    {
        return new ValueTask(_postgreSqlContainer.StartAsync());
    }

    public ValueTask DisposeAsync()
    {
        return _postgreSqlContainer.DisposeAsync();
    }

    [Fact]
    public async Task ExecuteCommand_SelectOne_ReturnsOne()
    {
        using var connection = new NpgsqlConnection(_postgreSqlContainer.GetConnectionString());

        await connection.OpenAsync();

        string sql = "SELECT 1";
        int expected = 1;

        await using var cmd = new NpgsqlCommand(sql, connection);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();

        var actual = reader.GetInt32(0);

        actual.Should().Be(expected);
    }

    [Fact]
    public async Task AddPriceColumn_ExistingProduct_PreservesProductAndAllowsPriceUpdate()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(_postgreSqlContainer.GetConnectionString());
        await connection.OpenAsync(cancellationToken);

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
                manufacturer_id uuid REFERENCES content.manufacturer (post_id) ON DELETE RESTRICT,
                FOREIGN KEY (post_id, post_type) REFERENCES posts (id, post_type) ON DELETE CASCADE
            );
            """;
        await using var create = new NpgsqlCommand(createSchema, connection);
        await create.ExecuteNonQueryAsync(cancellationToken);

        var productId = Guid.NewGuid();
        var manufacturerId = Guid.NewGuid();
        const string insertRows = """
            INSERT INTO posts (id, post_type, title)
            VALUES (@product_id, 'product', 'Test product'),
                   (@manufacturer_id, 'manufacturer', 'Test manufacturer');
            INSERT INTO content.manufacturer (post_id) VALUES (@manufacturer_id);
            INSERT INTO content.product (post_id, manufacturer_id) VALUES (@product_id, @manufacturer_id);
            """;
        await using var insert = new NpgsqlCommand(insertRows, connection);
        insert.Parameters.AddWithValue("product_id", productId);
        insert.Parameters.AddWithValue("manufacturer_id", manufacturerId);
        await insert.ExecuteNonQueryAsync(cancellationToken);

        await using var alter = new NpgsqlCommand("ALTER TABLE content.product ADD COLUMN price numeric NULL", connection);
        await alter.ExecuteNonQueryAsync(cancellationToken);

        const string selectProduct = """
            SELECT product_post.title, manufacturer_post.id, manufacturer_post.title, product.price
            FROM content.product AS product
            JOIN posts AS product_post ON product_post.id = product.post_id
            JOIN content.manufacturer AS manufacturer ON manufacturer.post_id = product.manufacturer_id
            JOIN posts AS manufacturer_post ON manufacturer_post.id = manufacturer.post_id
            WHERE product.post_id = @product_id
            """;
        await using var select = new NpgsqlCommand(selectProduct, connection);
        select.Parameters.AddWithValue("product_id", productId);

        await AssertProductAsync(expectedPrice: null);

        const decimal price = 125.75m;
        const string updatePrice = "UPDATE content.product SET price = @price WHERE post_id = @product_id";
        await using var update = new NpgsqlCommand(updatePrice, connection);
        update.Parameters.AddWithValue("price", price);
        update.Parameters.AddWithValue("product_id", productId);
        (await update.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);

        await AssertProductAsync(price);

        // The extension FK also protects the post type when a post is updated.
        const string changeType = "UPDATE posts SET post_type = 'manufacturer' WHERE id = @product_id";
        await using var change = new NpgsqlCommand(changeType, connection);
        change.Parameters.AddWithValue("product_id", productId);
        var error = await Assert.ThrowsAsync<PostgresException>(() => change.ExecuteNonQueryAsync(cancellationToken));
        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

        async Task AssertProductAsync(decimal? expectedPrice)
        {
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            (await reader.ReadAsync(cancellationToken)).Should().BeTrue();
            reader.GetString(0).Should().Be("Test product");
            reader.GetGuid(1).Should().Be(manufacturerId);
            reader.GetString(2).Should().Be("Test manufacturer");
            decimal? actualPrice = reader.IsDBNull(3) ? null : reader.GetDecimal(3);
            actualPrice.Should().Be(expectedPrice);
            (await reader.ReadAsync(cancellationToken)).Should().BeFalse();
        }
    }
}
