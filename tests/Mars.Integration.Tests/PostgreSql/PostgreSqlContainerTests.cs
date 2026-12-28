using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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

        await CreateContentSchemaAsync(connection, cancellationToken);

        var productId = Guid.NewGuid();
        var manufacturerId = Guid.NewGuid();
        await InsertProductAndManufacturerAsync(connection, productId, manufacturerId, cancellationToken);

        await AddPriceColumnAsync(connection, cancellationToken);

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveProduct_SharedTransaction_PersistsBothRowsOrRollsBackBoth(bool failBeforeCommit)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var connectionString = _postgreSqlContainer.GetConnectionString();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await CreateContentSchemaAsync(connection, cancellationToken);
        await AddPriceColumnAsync(connection, cancellationToken);

        var productId = Guid.NewGuid();
        const string title = "Transactional product";
        const decimal price = 125.75m;
        const string failureMessage = "Simulated failure before commit.";

        if (failBeforeCommit)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(SaveProductAsync);
            error.Message.Should().Be(failureMessage);
        }
        else
        {
            await SaveProductAsync();
        }

        await using var readConnection = new NpgsqlConnection(connectionString);
        await readConnection.OpenAsync(cancellationToken);
        await using var readContext = new PrototypePostContext(readConnection);
        var savedPost = await readContext.Posts.AsNoTracking().SingleOrDefaultAsync(post => post.Id == productId, cancellationToken);
        const string selectPrice = "SELECT price FROM content.product WHERE post_id = @product_id";
        await using var select = new NpgsqlCommand(selectPrice, readConnection);
        select.Parameters.AddWithValue("product_id", productId);
        var savedPrice = await select.ExecuteScalarAsync(cancellationToken);

        if (failBeforeCommit)
        {
            savedPost.Should().BeNull();
            savedPrice.Should().BeNull();
        }
        else
        {
            savedPost.Should().BeEquivalentTo(new PrototypePost { Id = productId, PostType = "product", Title = title });
            savedPrice.Should().Be(price);
        }

        async Task SaveProductAsync()
        {
            await using var writeContext = new PrototypePostContext(connection);
            await using var transaction = await writeContext.Database.BeginTransactionAsync(cancellationToken);
            writeContext.Posts.Add(new PrototypePost { Id = productId, PostType = "product", Title = title });
            (await writeContext.SaveChangesAsync(cancellationToken)).Should().Be(1);

            const string insertProduct = "INSERT INTO content.product (post_id, price) VALUES (@product_id, @price)";
            await using var insert = new NpgsqlCommand(insertProduct, connection, (NpgsqlTransaction)transaction.GetDbTransaction());
            insert.Parameters.AddWithValue("product_id", productId);
            insert.Parameters.AddWithValue("price", price);
            (await insert.ExecuteNonQueryAsync(cancellationToken)).Should().Be(1);

            if (failBeforeCommit)
            {
                throw new InvalidOperationException(failureMessage);
            }

            await transaction.CommitAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task DeleteManufacturer_ReferencedByProduct_RejectsDeletion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(_postgreSqlContainer.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await CreateContentSchemaAsync(connection, cancellationToken);

        var manufacturerId = Guid.NewGuid();
        await InsertProductAndManufacturerAsync(connection, Guid.NewGuid(), manufacturerId, cancellationToken);

        await using var context = new PrototypePostContext(connection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => context.Posts
            .Where(post => post.Id == manufacturerId)
            .ExecuteDeleteAsync(cancellationToken));
        error.SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        error.ConstraintName.Should().Be("product_manufacturer_id_fkey");
        (await context.Posts.AnyAsync(post => post.Id == manufacturerId, cancellationToken)).Should().BeTrue();
    }

    private static async Task CreateContentSchemaAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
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

    private static async Task InsertProductAndManufacturerAsync(
        NpgsqlConnection connection, Guid productId, Guid manufacturerId, CancellationToken cancellationToken)
    {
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
    }

    private static async Task AddPriceColumnAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var alter = new NpgsqlCommand("ALTER TABLE content.product ADD COLUMN price numeric NULL", connection);
        await alter.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed class PrototypePostContext(NpgsqlConnection connection)
        : DbContext(new DbContextOptionsBuilder<PrototypePostContext>().UseNpgsql(connection).Options)
    {
        public DbSet<PrototypePost> Posts => Set<PrototypePost>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var post = modelBuilder.Entity<PrototypePost>().ToTable("posts");
            post.Property(entity => entity.Id).HasColumnName("id");
            post.Property(entity => entity.PostType).HasColumnName("post_type");
            post.Property(entity => entity.Title).HasColumnName("title");
        }
    }

    private sealed class PrototypePost
    {
        public Guid Id { get; init; }
        public required string PostType { get; init; }
        public required string Title { get; init; }
    }
}
