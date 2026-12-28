using System.Globalization;
using FluentAssertions;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.PostgreSql;
using Mars.Integration.Tests.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NpgsqlTypes;
using Testcontainers.PostgreSql;

namespace Mars.Integration.Tests.Controllers.Posts;

public partial class ListPostGridFilterTests
{
    [IntegrationFact]
    public async Task ListProducts_PriceAndManufacturerFilters_ReturnStablePagesAndMatchGridContract()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var marker = $"Product-{_run}";
        var manufacturer = (Id: Guid.NewGuid(), Title: "Manufacturer A");
        var otherManufacturer = (Id: Guid.NewGuid(), Title: "Manufacturer B");
        var minPrice = Product(4, "A", 200m, manufacturer.Id);
        var middlePrice = Product(5, "B", 250m, manufacturer.Id);
        var lowerTie = Product(2, "C", 300m, manufacturer.Id);
        var higherTie = Product(3, "D", 300m, manufacturer.Id);
        var maxPrice = Product(1, "E", 499m, manufacturer.Id);
        var zeroPrice = Product(6, "F", 0m, manufacturer.Id);
        var aboveRange = Product(7, "G", 500m, manufacturer.Id);
        var missingPrice = Product(8, "H", null, manufacturer.Id);
        var otherMaker = Product(9, "I", 300m, otherManufacturer.Id);
        var missingMaker = Product(10, "J", 300m, null);
        ProductSeed[] products = [higherTie, missingPrice, maxPrice, middlePrice, otherMaker, lowerTie,
            zeroPrice, minPrice, aboveRange, missingMaker];
        (Guid Id, string Title)[] manufacturers = [manufacturer, otherManufacturer];

        var (priceKey, manufacturerKey) = await SeedProductsAsync(products, manufacturers, cancellationToken);

        await using var prototype = new PostgreSqlBuilder("postgres:15-alpine").Build();
        await prototype.StartAsync(cancellationToken);
        await using var connection = new NpgsqlConnection(prototype.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await ProductPrototype.CreateContentSchemaAsync(connection, cancellationToken);
        await ProductPrototype.AddPriceColumnAsync(connection, cancellationToken);
        await SeedProductPrototypeAsync(connection, products, manufacturers, cancellationToken);

        const int take = 3;
        var first = await ProductPrototype.ReadPageAsync(connection, manufacturer.Id, 200m, 499m, 0, take, cancellationToken);
        var second = await ProductPrototype.ReadPageAsync(connection, manufacturer.Id, 200m, 499m, take, take, cancellationToken);
        var empty = await ProductPrototype.ReadPageAsync(connection, manufacturer.Id, 200m, 499m, 2 * take, take, cancellationToken);
        first.Items.Select(row => row.Id).Should().Equal(minPrice.Id, middlePrice.Id, lowerTie.Id);
        second.Items.Select(row => row.Id).Should().Equal(higherTie.Id, maxPrice.Id);
        first.Items.Concat(second.Items).Select(row => row.Id).Should().OnlyHaveUniqueItems();
        first.TotalCount.Should().Be(5);
        second.TotalCount.Should().Be(5);
        empty.Items.Should().BeEmpty();
        empty.TotalCount.Should().Be(5);

        var allFromManufacturer = await ProductPrototype.ReadPageAsync(connection, manufacturer.Id, null, null, 0, 20, cancellationToken);
        allFromManufacturer.Items.Select(row => row.Id).Should().Equal(zeroPrice.Id, minPrice.Id, middlePrice.Id,
            lowerTie.Id, higherTie.Id, maxPrice.Id, aboveRange.Id, missingPrice.Id);
        allFromManufacturer.Items[0].Price.Should().Be(0m);
        allFromManufacturer.Items[^1].Price.Should().BeNull();
        allFromManufacturer.TotalCount.Should().Be(8);

        var rangeAcrossManufacturers = await ProductPrototype.ReadPageAsync(connection, null, 200m, 499m, 0, 20, cancellationToken);
        rangeAcrossManufacturers.Items.Select(row => row.Id).Should().Equal(minPrice.Id, middlePrice.Id,
            lowerTie.Id, higherTie.Id, otherMaker.Id, missingMaker.Id, maxPrice.Id);
        rangeAcrossManufacturers.Items.Single(row => row.Id == otherMaker.Id).Manufacturer.Should().Be(otherManufacturer.Title);
        rangeAcrossManufacturers.Items.Single(row => row.Id == missingMaker.Id).Manufacturer.Should().BeNull();
        rangeAcrossManufacturers.TotalCount.Should().Be(7);

        using var client = AppFixture.GetClient();
        // A1 sorts by title. These titles follow the price/ID order of the matching products.
        var query = new TablePostQueryRequest
        {
            Search = marker,
            Sort = nameof(PostListItemResponse.Title),
            PageSize = take,
            MetaFields = [priceKey, manufacturerKey],
            Filters =
            [
                new() { Key = priceKey, Op = PostGridFilterOps.Gte, Value = "200" },
                new() { Key = priceKey, Op = PostGridFilterOps.Lte, Value = "499" },
                new() { Key = manufacturerKey, Op = PostGridFilterOps.In, Values = [manufacturer.Id.ToString()] },
            ],
        };

        await AssertGridPageAsync(1, first);
        await AssertGridPageAsync(2, second);

        var emptyOffset = await ListOffsetAsync(client, OffsetQuery(2 * take));
        emptyOffset.Items.Should().BeEmpty();
        emptyOffset.HasMoreData.Should().BeFalse();
        emptyOffset.TotalCount.Should().Be(0);
        var emptyPage = await ListAsync(client, query with { Page = 3 });
        emptyPage.Items.Should().BeEmpty();
        emptyPage.HasMoreData.Should().BeFalse();
        emptyPage.TotalCount.Should().BeNull();
        emptyPage.TotalPages.Should().BeNull();
        emptyPage.Page.Should().Be(1);
        emptyPage.PageSize.Should().Be(BasicListQuery.DefaultPageSize);

        ProductSeed Product(int id, string suffix, decimal? price, Guid? manufacturerId) =>
            new(new Guid(id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), $"{marker} {suffix}", price, manufacturerId);

        ListPostQueryRequest OffsetQuery(int skip) => new()
        {
            Skip = skip, Take = take, Search = query.Search, Sort = query.Sort,
            MetaFields = query.MetaFields, Filters = query.Filters,
        };

        async Task AssertGridPageAsync(int pageNumber, (List<ProductPrototype.ProductRow> Items, int TotalCount) result)
        {
            var skip = (pageNumber - 1) * take;
            var hasMore = skip + result.Items.Count < result.TotalCount;
            var offsetPage = await ListOffsetAsync(client, OffsetQuery(skip));
            var page = await ListAsync(client, query with { Page = pageNumber });
            foreach (var rows in new[] { offsetPage.Items, page.Items })
            {
                rows.Select(row => new
                {
                    row.Id, row.Title, Price = row.MetaColumns![priceKey], Manufacturer = row.MetaColumns[manufacturerKey],
                }).Should().Equal(result.Items.Select(row => new
                {
                    row.Id, row.Title, Price = row.Price?.ToString(CultureInfo.InvariantCulture), row.Manufacturer,
                }));
            }

            offsetPage.TotalCount.Should().Be(result.TotalCount);
            offsetPage.HasMoreData.Should().Be(hasMore);
            page.TotalCount.Should().Be(result.TotalCount);
            page.HasMoreData.Should().Be(hasMore);
            page.Page.Should().Be(pageNumber);
            page.PageSize.Should().Be(take);
            page.TotalPages.Should().Be(2);
        }
    }

    private async Task<(string PriceKey, string ManufacturerKey)> SeedProductsAsync(
        ProductSeed[] products, (Guid Id, string Title)[] manufacturers, CancellationToken cancellationToken)
    {
        await using var db = DbContext;
        var userId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken);
        var postType = await db.PostTypes.Include(type => type.MetaFields).FirstAsync(type => type.TypeName == "post", cancellationToken);
        var price = new MetaFieldEntity { Id = Guid.NewGuid(), Title = "Price", Key = $"price_{_run}", Type = EMetaFieldType.Decimal, IsNullable = true };
        var manufacturer = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), Title = "Manufacturer", Key = $"manufacturer_{_run}",
            Type = EMetaFieldType.Relation, ModelName = "Post.post", IsNullable = true,
        };
        postType.MetaFields = [.. postType.MetaFields, price, manufacturer];
        db.MetaFields.AddRange(price, manufacturer);
        db.Posts.AddRange(manufacturers.Select(maker => Post(maker.Id, maker.Title)));
        var values = new List<PostMetaValueEntity>();
        foreach (var product in products)
        {
            db.Posts.Add(Post(product.Id, product.Title));
            if (product.Price is { } productPrice)
                values.Add(new() { Id = Guid.NewGuid(), PostId = product.Id, MetaFieldId = price.Id, Type = price.Type, Decimal = productPrice });
            if (product.ManufacturerId is { } manufacturerId)
                values.Add(new() { Id = Guid.NewGuid(), PostId = product.Id, MetaFieldId = manufacturer.Id, Type = manufacturer.Type, ModelId = manufacturerId });
        }

        await db.SavePostsWithMetaAsync(values, cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();
        return (price.Key, manufacturer.Key);

        PostEntity Post(Guid id, string title) => new()
        {
            Id = id, Title = title, Slug = $"b3-{id:N}", PostTypeId = postType.Id, UserId = userId,
        };
    }

    private static async Task SeedProductPrototypeAsync(NpgsqlConnection connection, ProductSeed[] products,
        (Guid Id, string Title)[] manufacturers, CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection);
        foreach (var (id, title) in manufacturers)
        {
            InsertPost(id, title, "manufacturer");
            var insert = new NpgsqlBatchCommand("INSERT INTO content.manufacturer (post_id) VALUES (@id)");
            insert.Parameters.AddWithValue("id", id);
            batch.BatchCommands.Add(insert);
        }

        foreach (var product in products)
        {
            InsertPost(product.Id, product.Title, "product");
            var insert = new NpgsqlBatchCommand("INSERT INTO content.product (post_id, price, manufacturer_id) VALUES (@id, @price, @manufacturer_id)");
            insert.Parameters.AddWithValue("id", product.Id);
            insert.Parameters.AddWithValue("price", NpgsqlDbType.Numeric, (object?)product.Price ?? DBNull.Value);
            insert.Parameters.AddWithValue("manufacturer_id", NpgsqlDbType.Uuid, (object?)product.ManufacturerId ?? DBNull.Value);
            batch.BatchCommands.Add(insert);
        }

        await batch.ExecuteNonQueryAsync(cancellationToken);

        void InsertPost(Guid id, string title, string type)
        {
            var insert = new NpgsqlBatchCommand("INSERT INTO posts (id, title, post_type) VALUES (@id, @title, @type)");
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("title", title);
            insert.Parameters.AddWithValue("type", type);
            batch.BatchCommands.Add(insert);
        }
    }

    private sealed record ProductSeed(Guid Id, string Title, decimal? Price, Guid? ManufacturerId);
}
