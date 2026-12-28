using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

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

        await using var db = DbContext;
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        const int take = 3;
        using var client = AppFixture.GetClient();
        var query = new TablePostQueryRequest
        {
            Search = marker,
            Sort = $"meta.{priceKey}",
            PageSize = take,
            MetaFields = [priceKey, manufacturerKey],
            Filters =
            [
                new() { Key = priceKey, Op = PostGridFilterOps.Gte, Value = "200" },
                new() { Key = priceKey, Op = PostGridFilterOps.Lte, Value = "499" },
                new() { Key = manufacturerKey, Op = PostGridFilterOps.In, Values = [manufacturer.Id.ToString()] },
            ],
        };

        await AssertGridPageAsync(1, [minPrice, middlePrice, lowerTie]);
        await AssertGridPageAsync(2, [higherTie, maxPrice]);
        await AssertGridPageAsync(3, []);

        var allByMaker = query.Filters!.Where(filter => filter.Key == manufacturerKey).ToArray();
        var asc = await ListOffsetAsync(client, OffsetQuery(0) with { Take = 20, Filters = allByMaker });
        asc.Items.Select(row => row.Id).Should().Equal(zeroPrice.Id, minPrice.Id, middlePrice.Id,
            lowerTie.Id, higherTie.Id, maxPrice.Id, aboveRange.Id, missingPrice.Id);
        asc.TotalCount.Should().Be(8);

        var desc = await ListOffsetAsync(client, OffsetQuery(0) with
        {
            Take = 20, Sort = $"-meta.{priceKey}", Filters = allByMaker,
        });
        desc.Items.Select(row => row.Id).Should().Equal(aboveRange.Id, maxPrice.Id, lowerTie.Id,
            higherTie.Id, middlePrice.Id, minPrice.Id, zeroPrice.Id, missingPrice.Id);

        var overallUrl = client.Request("/api/Post/list/page").AppendQueryParam("Search", marker)
            .AppendQueryParam("PageSize", 20).AppendQueryParam("MetaFields", query.MetaFields);
        var overall = await overallUrl.GetJsonAsync<PagingResult<PostListItemResponse>>();
        var overallSql = await ReadSqlAsync(null, null, 0, 20);
        overall.Items.Select(row => row.Id).Should().Equal(overallSql.GetProperty("items").EnumerateArray()
            .Select(row => row.GetProperty("id").GetGuid()));
        overall.TotalCount.Should().Be(products.Length).And.Be(overallSql.GetProperty("total").GetInt32());

        ProductSeed Product(int id, string suffix, decimal? price, Guid? manufacturerId) =>
            new(new Guid(id, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0), $"{marker} {suffix}", price, manufacturerId);

        ListPostQueryRequest OffsetQuery(int skip) => new()
        {
            Skip = skip, Take = take, Search = query.Search, Sort = query.Sort,
            MetaFields = query.MetaFields, Filters = query.Filters,
        };

        async Task AssertGridPageAsync(int pageNumber, ProductSeed[] expected)
        {
            var skip = (pageNumber - 1) * take;
            var sql = await ReadSqlAsync("post", query.Filters, skip, take);
            sql.GetProperty("total").GetInt32().Should().Be(5);
            var sqlRows = sql.GetProperty("items").EnumerateArray().ToArray();
            sqlRows.Select(row => row.GetProperty("id").GetGuid()).Should().Equal(expected.Select(row => row.Id));

            var offsetPage = await ListOffsetAsync(client, OffsetQuery(skip));
            var page = await ListAsync(client, query with { Page = pageNumber });
            foreach (var rows in new[] { offsetPage.Items, page.Items })
            {
                rows.Select(row => new
                {
                    row.Id, row.Title, Price = row.MetaColumns![priceKey], Manufacturer = row.MetaColumns[manufacturerKey],
                }).Should().Equal(sqlRows.Select(row =>
                {
                    var cells = row.GetProperty("grid_columns").EnumerateArray();
                    var price = cells.Single(cell => cell.GetProperty("field").GetProperty("key").GetString() == priceKey);
                    var maker = cells.Single(cell => cell.GetProperty("field").GetProperty("key").GetString() == manufacturerKey);
                    return new
                    {
                        Id = row.GetProperty("id").GetGuid(), Title = row.GetProperty("title").GetString()!,
                        Price = (string?)price.GetProperty("values")[0].GetProperty("decimal").GetDecimal().ToString(CultureInfo.InvariantCulture),
                        Manufacturer = maker.GetProperty("post_titles").GetString(),
                    };
                }));
            }

            var hasMore = sql.GetProperty("has_more").GetBoolean();
            offsetPage.TotalCount.Should().Be(5);
            offsetPage.HasMoreData.Should().Be(hasMore);
            page.TotalCount.Should().Be(5);
            page.HasMoreData.Should().Be(hasMore);
            page.Page.Should().Be(pageNumber);
            page.PageSize.Should().Be(take);
            page.TotalPages.Should().Be(2);
        }

        async Task<JsonElement> ReadSqlAsync(string? type, IReadOnlyCollection<PostGridFilter>? filters, int skip, int size)
        {
            await using var command = new NpgsqlCommand("SELECT cms.read_post_grid(NULL::jsonb, @query::jsonb)", connection);
            command.Parameters.AddWithValue("query", JsonSerializer.Serialize(new
            {
                type, search = marker, sort = type is null ? null : query.Sort, skip, take = size,
                filters, meta_fields = query.MetaFields,
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower }));
            using var document = JsonDocument.Parse((string)(await command.ExecuteScalarAsync(cancellationToken))!);
            return document.RootElement.Clone();
        }
    }

    [IntegrationFact]
    public async Task ReadPosts_DeletedPost_IsVisibleOnlyInAdminCardAndGrid()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var admin = AppFixture.GetClient();
        using var guest = AppFixture.GetClient(isAnonymous: true);
        var marker = $"Visibility-{_run}";
        var visible = await CreatePostAsync(admin, $"{marker} visible", null, null);
        var hidden = await CreatePostAsync(admin, $"{marker} hidden", null, null);
        await using (var db = DbContext)
        {
            await db.Posts.Where(post => post.Id == hidden)
                .ExecuteUpdateAsync(setters => setters.SetProperty(post => post.DeletedAt, DateTimeOffset.UtcNow), cancellationToken);
        }

        var query = new TablePostQueryRequest { Search = marker, Sort = "Id", PageSize = 10 };
        var guestPage = await ListAsync(guest, query);
        guestPage.Items.Select(row => row.Id).Should().Equal(visible);
        guestPage.TotalCount.Should().Be(1);
        (await ListAsync(admin, query)).TotalCount.Should().Be(2);

        var guestCard = await guest.Request("/api/Post", hidden).AllowAnyHttpStatus().GetAsync(cancellationToken: cancellationToken);
        guestCard.StatusCode.Should().Be(404);
        var adminCard = await admin.Request("/api/Post", hidden).GetJsonAsync<PostDetailResponse>(cancellationToken: cancellationToken);
        adminCard.Id.Should().Be(hidden);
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

    private sealed record ProductSeed(Guid Id, string Title, decimal? Price, Guid? ManufacturerId);
}
