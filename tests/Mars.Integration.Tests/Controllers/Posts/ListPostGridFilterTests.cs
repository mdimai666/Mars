using System.Text.Json;
using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Data.Repositories.Helpers;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Microsoft.AspNetCore.Http;
using Mars.Integration.Tests.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Mars.Integration.Tests.Controllers.Posts;

/// <summary>Фильтры колонок грида постов (базовые колонки + мета-поля)</summary>
public partial class ListPostGridFilterTests : ApplicationTests
{
    const string _listUrl = "/api/Post/by-type/post/list/page";

    readonly string _run = Guid.NewGuid().ToString("N")[..8];

    public ListPostGridFilterTests(ApplicationFixture appFixture) : base(appFixture) { }

    async Task<(string CodeKey, string NumKey)> AddFieldsAsync()
    {
        var ef = AppFixture.MarsDbContext();
        var codeField = new MetaFieldEntity
        {
            Id = Guid.NewGuid(),
            Title = "Code",
            Key = $"code_{_run}",
            Type = EMetaFieldType.String,
            Default = new() { StringShort = "default code" },
            IsNullable = true,
            CreatedAt = DateTimeOffset.Now,
        };
        var numField = new MetaFieldEntity
        {
            Id = Guid.NewGuid(),
            Title = "Num",
            Key = $"num_{_run}",
            Type = EMetaFieldType.Int,
            IsNullable = true,
            CreatedAt = DateTimeOffset.Now,
        };

        var postType = await ef.PostTypes.Include(s => s.MetaFields).FirstAsync(s => s.TypeName == "post");
        postType.MetaFields = [.. postType.MetaFields, codeField, numField];
        await ef.MetaFields.AddRangeAsync(codeField, numField);
        await ef.SaveChangesAsync();
        ef.ChangeTracker.Clear();
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        return (codeField.Key, numField.Key);
    }

    static async Task<Guid> CreatePostAsync(IFlurlClient client, string title, string? status, IReadOnlyDictionary<string, JsonNode>? meta)
    {
        var request = new CreatePostJsonRequest { Title = title, Type = "post", Status = status, Meta = meta };

        var response = await client.Request("/api/PostJson").AllowAnyHttpStatus().PostJsonAsync(request);
        if (response.StatusCode != StatusCodes.Status201Created)
            throw new InvalidOperationException($"create failed {(int)response.StatusCode}: {await response.GetStringAsync()}");

        return (await response.GetJsonAsync<PostJsonResponse>()).Id;
    }

    static Task<PagingResult<PostListItemResponse>> ListAsync(IFlurlClient client, TablePostQueryRequest request)
    {
        var url = client.Request(_listUrl).AppendQueryParam(request with { Filters = null });
        AppendGridFilters(url, request.Filters);
        return url.GetJsonAsync<PagingResult<PostListItemResponse>>();
    }

    /// <summary>GET list/offset с фильтрами в query (путь грида админки)</summary>
    static Task<ListDataResult<PostListItemResponse>> ListOffsetAsync(IFlurlClient client, ListPostQueryRequest request)
    {
        var url = client.Request("/api/Post/by-type/post/list/offset").AppendQueryParam(request with { Filters = null });
        AppendGridFilters(url, request.Filters);
        return url.GetJsonAsync<ListDataResult<PostListItemResponse>>();
    }

    /// <summary>Фильтры грида в query: indexed-формат, как сериализует веб-клиент</summary>
    static IFlurlRequest AppendGridFilters(IFlurlRequest request, IReadOnlyCollection<PostGridFilter>? filters)
    {
        if (filters is not { Count: > 0 }) return request;

        var i = 0;
        foreach (var filter in filters)
        {
            request.AppendQueryParam($"Filters[{i}].Key", filter.Key)
                   .AppendQueryParam($"Filters[{i}].Op", filter.Op);

            if (filter.Value is not null)
                request.AppendQueryParam($"Filters[{i}].Value", filter.Value);

            if (filter.Values is not null)
            {
                for (var j = 0; j < filter.Values.Length; j++)
                    request.AppendQueryParam($"Filters[{i}].Values[{j}]", filter.Values[j]);
            }

            i++;
        }

        return request;
    }

    [IntegrationFact]
    public async Task ListTable_Filters_Title_MetaString_NumberRange_Presence()
    {
        //Arrange
        var client = AppFixture.GetClient();
        var (codeKey, numKey) = await AddFieldsAsync();

        await CreatePostAsync(client, $"Alpha {_run}", "draft", new Dictionary<string, JsonNode>
        {
            [codeKey] = $"ABC-{_run}",
            [numKey] = 5,
        });
        await CreatePostAsync(client, $"Beta {_run}", "draft", new Dictionary<string, JsonNode>
        {
            [codeKey] = $"abc-{_run} second",
            [numKey] = 10,
        });
        await CreatePostAsync(client, $"Gamma {_run}", "publish", new Dictionary<string, JsonNode>
        {
            [codeKey] = $"XYZ-{_run}",
            [numKey] = 15,
        });

        //Act/Assert: заголовок — поиск подстроки
        var byTitle = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = "title", Op = PostGridFilterOps.Contains, Value = $"Alpha {_run}" }],
        });
        byTitle.TotalCount.Should().Be(1);

        // тот же фильтр через GET (query) — путь грида админки
        var byTitleOffset = await ListOffsetAsync(client, new ListPostQueryRequest
        {
            Take = 50,
            Filters = [new PostGridFilter { Key = "title", Op = PostGridFilterOps.Contains, Value = $"Alpha {_run}" }],
        });
        byTitleOffset.TotalCount.Should().Be(1);

        // мета-строка — без учёта регистра (оба значения «ABC-…» и «abc-…»)
        var byMetaString = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = codeKey, Op = PostGridFilterOps.Contains, Value = $"abc-{_run}" }],
        });
        byMetaString.TotalCount.Should().Be(2);

        // мета-число — диапазон от
        var byNumberFrom = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = numKey, Op = PostGridFilterOps.Gte, Value = "10" }],
        });
        byNumberFrom.TotalCount.Should().Be(2);

        // мета-число — диапазон от…до
        var byNumberRange = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters =
            [
                new PostGridFilter { Key = numKey, Op = PostGridFilterOps.Gte, Value = "6" },
                new PostGridFilter { Key = numKey, Op = PostGridFilterOps.Lte, Value = "12" },
            ],
        });
        byNumberRange.TotalCount.Should().Be(1);

        // заполнено / пусто
        var notEmpty = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = codeKey, Op = PostGridFilterOps.NotEmpty }],
        });
        notEmpty.TotalCount.Should().Be(3);

        var empty = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = codeKey, Op = PostGridFilterOps.Empty }],
        });
        empty.TotalCount.Should().BeGreaterThan(0); // демо-посты сида без значения поля
    }

    [IntegrationFact]
    public async Task ListPost_SearchAndStatusFilter_PreservesOrderAndPaginationForBothRoutes()
    {
        var client = AppFixture.GetClient();
        var (_, numKey) = await AddFieldsAsync();
        var marker = $"Grid-{_run}";
        var third = await CreatePostAsync(client, $"{marker} C", "draft", new Dictionary<string, JsonNode> { [numKey] = 12 });
        var first = await CreatePostAsync(client, $"{marker} A", "draft", new Dictionary<string, JsonNode> { [numKey] = 0 });
        var second = await CreatePostAsync(client, $"{marker} B", "draft", null);
        await CreatePostAsync(client, $"{marker} D", "publish", null);
        await CreatePostAsync(client, $"Other-{_run}", "draft", null);

        var query = new TablePostQueryRequest
        {
            Search = marker,
            Sort = nameof(PostListItemResponse.Title),
            PageSize = 2,
            MetaFields = [numKey],
            Filters = [new PostGridFilter { Key = "status", Op = PostGridFilterOps.In, Values = ["draft"] }],
        };

        Task<ListDataResult<PostListItemResponse>> Offset(int skip) => ListOffsetAsync(client, new ListPostQueryRequest
        {
            Skip = skip,
            Take = query.PageSize,
            Search = query.Search,
            Sort = query.Sort,
            MetaFields = query.MetaFields,
            Filters = query.Filters,
        });

        var head = await Offset(0);
        var page1 = await ListAsync(client, query);
        head.Items.Select(x => x.Id).Should().Equal(first, second);
        head.Items.First().MetaColumns![numKey].Should().Be("0");
        head.Items.Last().MetaColumns![numKey].Should().BeNull();
        head.HasMoreData.Should().BeTrue();
        head.TotalCount.Should().Be(3);
        page1.Items.Should().BeEquivalentTo(head.Items, options => options.WithStrictOrdering());
        page1.HasMoreData.Should().BeTrue();
        page1.TotalCount.Should().Be(3);
        page1.TotalPages.Should().Be(2);

        var tail = await Offset(2);
        var page2 = await ListAsync(client, query with { Page = 2 });
        var last = tail.Items.Should().ContainSingle().Subject;
        last.Id.Should().Be(third);
        last.MetaColumns![numKey].Should().Be("12");
        tail.HasMoreData.Should().BeFalse();
        tail.TotalCount.Should().Be(3);
        page2.Items.Should().BeEquivalentTo(tail.Items);
        page2.Page.Should().Be(2);
        page2.PageSize.Should().Be(2);
        page2.HasMoreData.Should().BeFalse();
        page2.TotalCount.Should().Be(3);

        var empty = await Offset(4);
        var page3 = await ListAsync(client, query with { Page = 3 });
        empty.Items.Should().BeEmpty();
        empty.HasMoreData.Should().BeFalse();
        empty.TotalCount.Should().Be(3);
        page3.Items.Should().BeEmpty();
        page3.HasMoreData.Should().BeFalse();
        page3.TotalCount.Should().Be(3);
        page3.TotalPages.Should().Be(2);
        page3.Page.Should().Be(3);
        page3.PageSize.Should().Be(2);
    }

    [IntegrationFact]
    public async Task ListPost_WithCategories_PaginatesPostsBeforeExpandingCategories()
    {
        var client = AppFixture.GetClient();
        var marker = $"Category-{_run}";
        var second = await CreatePostAsync(client, $"{marker} B", "draft", null);
        var first = await CreatePostAsync(client, $"{marker} A", "draft", null);
        var categories = _fixture.CreateMany<PostCategoryEntity>(2).ToArray();
        var db = AppFixture.MarsDbContext();
        db.PostCategories.AddRange(categories);
        db.Set<PostPostCategoriesEntity>().AddRange(categories.Select(c =>
            new PostPostCategoriesEntity { PostId = first, PostCategoryId = c.Id }));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var offset = new ListPostQueryRequest
        {
            Search = marker, Sort = nameof(PostListItemResponse.Title), Take = 1, IncludeCategory = true,
        };
        var page = new TablePostQueryRequest
        {
            Search = marker, Sort = nameof(PostListItemResponse.Title), PageSize = 1, IncludeCategory = true,
        };
        var head = await ListOffsetAsync(client, offset);
        var page1 = await ListAsync(client, page);
        head.TotalCount.Should().Be(2);
        head.HasMoreData.Should().BeTrue();
        var post = head.Items.Should().ContainSingle().Subject;
        post.Id.Should().Be(first);
        post.Categories!.Select(c => c.Id).Should().BeEquivalentTo(categories.Select(c => c.Id));
        page1.Items.Should().BeEquivalentTo(head.Items);

        var tail = await ListOffsetAsync(client, offset with { Skip = 1 });
        var page2 = await ListAsync(client, page with { Page = 2 });
        tail.HasMoreData.Should().BeFalse();
        var other = tail.Items.Should().ContainSingle().Subject;
        other.Id.Should().Be(second);
        other.Categories.Should().BeEmpty();
        page2.Items.Should().BeEquivalentTo(tail.Items);

        var omitted = await ListOffsetAsync(client, offset with { IncludeCategory = false });
        omitted.Items.Single().Categories.Should().BeNull();
    }

    [IntegrationFact]
    public async Task ListAndReadPost_OptionalDecimalValue_UsesTypedStorageBeforePaging()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var marker = $"Prices-{_run}";
        await using var db = DbContext;
        var typeId = await db.PostTypes.Where(type => type.TypeName == "post")
            .Select(type => type.Id).SingleAsync(cancellationToken);
        var first = await CreatePostAsync(client, $"{marker} A", "draft", null);
        var second = await CreatePostAsync(client, $"{marker} B", "draft", null);
        var missing = await CreatePostAsync(client, $"{marker} C", "draft", null);
        var field = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), Key = $"price_{_run}", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true, PostTypeId = typeId,
        };
        db.MetaFields.Add(field);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        await UpdatePriceAsync(first, 12.25m);
        await UpdatePriceAsync(second, 30.5m);
        await AssertPriceAsync(first, 12.25m);

        var updated = await UpdatePriceAsync(first, 42.375m);
        await AssertPriceAsync(first, 42.375m);

        var sort = PostTypeGridConstants.MetaSortPrefix + field.Key;
        var query = new ListPostQueryRequest { Search = marker, Take = 1, Sort = sort, MetaFields = [field.Key] };
        var page1 = await ListOffsetAsync(client, query);
        var page2 = await ListOffsetAsync(client, query with { Skip = 1 });
        var page3 = await ListOffsetAsync(client, query with { Skip = 2 });
        page1.Items.Select(item => item.Id).Should().Equal(second);
        page2.Items.Select(item => item.Id).Should().Equal(first);
        page2.Items.Single().MetaColumns![field.Key].Should().Be("42.375");
        page3.Items.Select(item => item.Id).Should().Equal(missing);
        page3.Items.Single().MetaColumns![field.Key].Should().BeNull();

        var range = await ListAsync(client, new TablePostQueryRequest
        {
            Search = marker, PageSize = 1, Sort = "-" + sort,
            Filters =
            [
                new() { Key = field.Key, Op = PostGridFilterOps.Gte, Value = "30.5" },
                new() { Key = field.Key, Op = PostGridFilterOps.Lte, Value = "42.375" },
            ],
        });
        range.TotalCount.Should().Be(2);
        range.Items.Select(item => item.Id).Should().Equal(first);

        await client.Request("/api/PostJson").PutJsonAsync(updated with
        {
            Meta = new Dictionary<string, JsonNode> { [field.Key] = new JsonArray() },
        });
        (await db.PostMetaValues.AnyAsync(value => value.PostId == first && value.MetaFieldId == field.Id, cancellationToken))
            .Should().BeFalse();
        var typed = await db.Database.SqlQuery<decimal?>($"""
            SELECT decimal_value AS "Value"
            FROM cms.read_post_decimal_values({typeId}, {new[] { field.Id }}, {new[] { first }})
            """).ToListAsync(cancellationToken);
        typed.Should().BeEmpty();

        async Task<UpdatePostJsonRequest> UpdatePriceAsync(Guid id, decimal price)
        {
            var post = await client.Request("/api/PostJson", id).GetJsonAsync<PostJsonResponse>();
            var update = new UpdatePostJsonRequest
            {
                Id = id, ExpectedVersion = post.Version, Title = post.Title, Slug = post.Slug, Type = "post", Tags = [],
                Content = null, Status = "draft", Excerpt = null, LangCode = null,
                Meta = new Dictionary<string, JsonNode> { [field.Key] = JsonValue.Create(price)! },
            };
            var saved = await client.Request("/api/PostJson").PutJsonAsync(update).ReceiveJson<PostJsonResponse>();
            return update with { ExpectedVersion = saved.Version };
        }

        async Task AssertPriceAsync(Guid postId, decimal expected)
        {
            var detail = await client.Request("/api/PostJson", postId).GetJsonAsync<PostJsonResponse>();
            ((JsonElement)detail.Meta[field.Key]!).GetDecimal().Should().Be(expected);
            var noCopies = await db.Database.SqlQuery<bool>($"""
                SELECT NOT EXISTS (SELECT FROM cms.post_scalar_list_values WHERE post_id = {postId} AND field_id = {field.Id}) AS "Value"
                """).SingleAsync(cancellationToken);
            noCopies.Should().BeTrue();
            var typedPrice = await db.Database.SqlQuery<decimal>($"""
                SELECT decimal_value AS "Value"
                FROM cms.read_post_decimal_values({typeId}, {new[] { field.Id }}, {new[] { postId }})
                """).SingleAsync(cancellationToken);
            typedPrice.Should().Be(expected);
        }
    }

    [IntegrationFact]
    public async Task ListPost_OptionalIntegerAndShortString_UsesTypedFiltersAndNumericSort()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var marker = $"Stock-{_run}";
        var (codeKey, _) = await AddFieldsAsync();
        await using var db = DbContext;
        var codeField = await db.MetaFields.AsNoTracking().SingleAsync(field => field.Key == codeKey, cancellationToken);
        var stockField = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), Key = $"stock_{_run}", Title = "Stock",
            Type = EMetaFieldType.Int, IsNullable = true, PostTypeId = codeField.PostTypeId,
        };
        db.MetaFields.Add(stockField);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var first = await CreatePostAsync(client, $"{marker} A", "draft", Values("FRESH", 2));
        var second = await CreatePostAsync(client, $"{marker} B", "draft", Values("fresh", 100));
        var missing = await CreatePostAsync(client, $"{marker} C", "draft", null);
        var setTypedStock = $"UPDATE cms.post_type_{stockField.PostTypeId:N} SET field_{stockField.Id:N} = {{0}} WHERE post_id = {{1}}";
        await db.Database.ExecuteSqlRawAsync(setTypedStock, [10, second], cancellationToken);

        var result = await client.Request("/api/PostJson", second).GetJsonAsync<PostJsonResponse>();
        ((JsonElement)result.Meta[stockField.Key]!).GetInt32().Should().Be(10);
        using var cmsAdmin = AppFixture.CreateCmsAdminScope();
        var repository = cmsAdmin.ServiceProvider.GetRequiredService<IPostRepository>();
        var detail = await repository.GetDetail(second, cancellationToken);
        detail!.MetaValues[codeKey].MetaField.Default!.StringShort.Should().Be("default code");

        var query = new ListPostQueryRequest
        {
            Search = marker, Take = 1, Sort = PostTypeGridConstants.MetaSortPrefix + stockField.Key,
            MetaFields = [codeKey, stockField.Key],
            Filters =
            [
                new() { Key = codeKey, Op = PostGridFilterOps.Contains, Value = "fresh" },
                new() { Key = stockField.Key, Op = PostGridFilterOps.Lte, Value = "10" },
            ],
        };
        var head = await ListOffsetAsync(client, query);
        head.TotalCount.Should().Be(2);
        head.Items.Select(item => item.Id).Should().Equal(first);
        var tail = await ListOffsetAsync(client, query with { Skip = 1 });
        tail.Items.Select(item => item.Id).Should().Equal(second);
        tail.Items.Single().MetaColumns![stockField.Key].Should().Be("10");
        tail.Items.Single().MetaColumns![codeKey].Should().Be("fresh");
        var blank = await ListOffsetAsync(client, query with { Filters = [new() { Key = stockField.Key, Op = PostGridFilterOps.Empty }] });
        blank.Items.Select(item => item.Id).Should().Equal(missing);

        Dictionary<string, JsonNode> Values(string code, int stock) => new()
        {
            [codeKey] = JsonValue.Create(code)!,
            [stockField.Key] = JsonValue.Create(stock)!,
        };
    }

    [IntegrationFact]
    public async Task CreatePost_ProductWithPriceAndManufacturer_SavesBothValuesAndRejectsInvalidTargets()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        await using var db = DbContext;
        var manufacturer = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = $"maker_{_run}", Title = "Manufacturer" };
        var product = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = $"product_{_run}", Title = "Product" };
        var relation = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = product, Key = "manufacturer", Title = "Manufacturer",
            Type = EMetaFieldType.Relation, IsNullable = true, ModelName = $"Post.{manufacturer.TypeName}",
        };
        var price = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = product, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        const decimal productPrice = 123.4567890123456789m;
        db.PostTypes.Add(manufacturer);
        db.MetaFields.AddRange(relation, price);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var target = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = manufacturer.TypeName, Title = "Test manufacturer",
        }).ReceiveJson<PostJsonResponse>();
        var otherProduct = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = product.TypeName, Title = "Other product",
        }).ReceiveJson<PostJsonResponse>();
        var productRequest = new CreatePostJsonRequest
        {
            Id = Guid.NewGuid(), Type = product.TypeName, Title = "Linked product", Meta = ProductValues(target.Id),
        };
        var created = await client.Request("/api/PostJson").PostJsonAsync(productRequest).ReceiveJson<PostJsonResponse>();
        created.Id.Should().Be(productRequest.Id!.Value);
        ((JsonElement)created.Meta[relation.Key]!).GetProperty("id").GetGuid().Should().Be(target.Id);
        ((JsonElement)created.Meta[price.Key]!).GetDecimal().Should().Be(productPrice);
        (await PostReferenceStorage.Query(db, product.Id, [relation.Id], [created.Id]).SingleAsync(cancellationToken))
            .TargetId.Should().Be(target.Id);
        (await PostScalarStorage.Query(db, product.Id, [price.Id], [created.Id]).SingleAsync(cancellationToken))
            .Decimal.Should().Be(productPrice);

        var query = new ListPostQueryRequest { MetaFields = [relation.Key, price.Key] };
        var url = client.Request("/api/Post/by-type", product.TypeName, "list/offset").AppendQueryParam(query);
        AppendGridFilters(url, [new() { Key = relation.Key, Op = PostGridFilterOps.In, Values = [target.Id.ToString()] }]);
        var filtered = await url.GetJsonAsync<ListDataResult<PostListItemResponse>>();
        var matched = filtered.Items.Should().ContainSingle().Subject;
        matched.Id.Should().Be(created.Id);
        matched.MetaColumns![relation.Key].Should().Be(target.Title);
        matched.MetaColumns[price.Key].Should().Be("123.4567890123456789");

        await client.Request("/api/PostType").PutJsonAsync(_fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = manufacturer.Id, ExpectedVersion = manufacturer.Version, TypeName = $"renamed_{_run}", Title = manufacturer.Title,
            EnabledFeatures = [], Disabled = false, MetaFields = [], PostStatusList = [],
        });
        var detail = await client.Request("/api/PostJson", created.Id).GetJsonAsync<PostJsonResponse>();
        ((JsonElement)detail.Meta[relation.Key]!).GetProperty("id").GetGuid().Should().Be(target.Id);

        foreach (var invalidTarget in new[] { Guid.NewGuid(), otherProduct.Id })
        {
            var rejectedId = Guid.NewGuid();
            var badTarget = await client.Request("/api/PostJson").AllowAnyHttpStatus()
                .PostJsonAsync(productRequest with { Id = rejectedId, Title = "Wrong target", Meta = ProductValues(invalidTarget) });
            badTarget.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await badTarget.GetStringAsync());
            (await db.Posts.AnyAsync(post => post.Id == rejectedId, cancellationToken)).Should().BeFalse();
            (await db.PostMetaValues.AnyAsync(value => value.PostId == rejectedId, cancellationToken)).Should().BeFalse();
        }
        (await db.Posts.CountAsync(post => post.PostTypeId == product.Id, cancellationToken)).Should().Be(2);

        var delete = await client.Request("/api/Post", target.Id).AllowAnyHttpStatus().DeleteAsync();
        delete.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await delete.GetStringAsync());
        var deleteMany = await client.Request("/api/Post/DeleteMany").AppendQueryParam("ids", new[] { target.Id, otherProduct.Id })
            .AllowAnyHttpStatus().DeleteAsync();
        deleteMany.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await deleteMany.GetStringAsync());
        (await db.Posts.AnyAsync(post => post.Id == otherProduct.Id, cancellationToken)).Should().BeTrue();
        var deleteType = await client.Request("/api/PostType", manufacturer.Id).AllowAnyHttpStatus().DeleteAsync();
        deleteType.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await deleteType.GetStringAsync());

        await db.Database.ExecuteSqlAsync($"""
            UPDATE cms.post_reference_values SET target_post_id = NULL
            WHERE post_id = {created.Id} AND field_id = {relation.Id}
            """, cancellationToken);
        var cleared = await client.Request("/api/PostJson", created.Id).GetJsonAsync<PostJsonResponse>();
        cleared.Meta[relation.Key].Should().BeNull();
        await client.Request("/api/Post", target.Id).DeleteAsync();
        (await db.Posts.AnyAsync(post => post.Id == target.Id, cancellationToken)).Should().BeFalse();

        Dictionary<string, JsonNode> ProductValues(Guid manufacturerId) => new()
        {
            [relation.Key] = JsonValue.Create(manufacturerId)!,
            [price.Key] = JsonValue.Create(productPrice)!,
        };
    }

    [IntegrationFact]
    public async Task UpdatePost_ChangeTypeAndStatus_ValidatesAndReplacesFieldsAtomically()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        await using var db = DbContext;
        var maker = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = $"maker_{_run}", Title = "Manufacturer" };
        var oldType = ProductType("draft_product", "draft");
        var newType = ProductType("listed_product", "listed");
        var oldPrice = Field(oldType, "price", EMetaFieldType.Decimal);
        var newPrice = Field(newType, "price", EMetaFieldType.Decimal, isNullable: false);
        var relation = Field(newType, "manufacturer", EMetaFieldType.Relation);
        relation.ModelName = $"Post.{maker.TypeName}";
        db.PostTypes.Add(maker);
        db.MetaFields.AddRange(oldPrice, newPrice, relation);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var manufacturer = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = maker.TypeName, Title = "Manufacturer",
        }).ReceiveJson<PostJsonResponse>();
        var product = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = oldType.TypeName, Title = "Draft product", Status = "draft",
            Meta = new Dictionary<string, JsonNode> { [oldPrice.Key] = JsonValue.Create(12.5m)! },
        }).ReceiveJson<PostJsonResponse>();
        var posts = db.Posts.AsNoTracking().Where(post => post.Id == product.Id);
        var version = await posts.Select(post => post.Version).SingleAsync(cancellationToken);
        var request = new UpdatePostJsonRequest
        {
            Id = product.Id, ExpectedVersion = product.Version, Type = newType.TypeName, Title = "Listed product", Slug = product.Slug, Tags = [],
            Status = "listed", Content = null, Excerpt = null, LangCode = null, Meta = Values(manufacturer.Id),
        };

        var rejected = await client.Request("/api/PostJson").AllowAnyHttpStatus()
            .PutJsonAsync(request with { Meta = Values(Guid.NewGuid()) });
        rejected.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await rejected.GetStringAsync());
        var unchanged = await posts.SingleAsync(cancellationToken);
        unchanged.PostTypeId.Should().Be(oldType.Id);
        unchanged.StatusId.Should().Be(oldType.Statuses.Single().Id);
        unchanged.Title.Should().Be(product.Title);
        unchanged.Version.Should().Be(version);
        (await PostScalarStorage.Query(db, oldType.Id, [oldPrice.Id], [product.Id]).SingleAsync(cancellationToken))
            .Decimal.Should().Be(12.5m);

        var updated = await client.Request("/api/PostJson").PutJsonAsync(request).ReceiveJson<PostJsonResponse>();
        updated.Type.Should().Be(newType.TypeName);
        updated.Title.Should().Be(request.Title);
        ((JsonElement)updated.Meta[newPrice.Key]!).GetDecimal().Should().Be(18.75m);
        ((JsonElement)updated.Meta[relation.Key]!).GetProperty("id").GetGuid().Should().Be(manufacturer.Id);
        (await posts.Select(post => post.StatusId).SingleAsync(cancellationToken)).Should().Be(newType.Statuses.Single().Id);
        (await db.PostMetaValues.AnyAsync(value => value.PostId == product.Id && value.MetaFieldId == oldPrice.Id, cancellationToken))
            .Should().BeFalse();
        (await PostScalarStorage.Query(db, newType.Id, [newPrice.Id], [product.Id]).SingleAsync(cancellationToken))
            .Decimal.Should().Be(18.75m);

        var stale = await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Database.SqlQuery<long>($"""
                SELECT cms.update_post(jsonb_build_object('user_id', {Mars.Test.Common.Constants.UserConstants.TestUserId}::uuid, 'roles', '[]'::jsonb), {product.Id}, {version},
                    {oldType.TypeName}, 'Stale edit', {product.Slug}, ARRAY[]::text[], 'draft',
                    NULL, NULL, '', ARRAY[]::uuid[], NULL) AS "Value"
                """).SingleAsync(cancellationToken));
        stale.ConstraintName.Should().Be("cms_update_post_version");
        (await posts.Select(post => post.Title).SingleAsync(cancellationToken)).Should().Be(request.Title);

        PostTypeEntity ProductType(string name, string status) => new()
        {
            Id = Guid.NewGuid(), TypeName = $"{name}_{_run}", Title = name, EnabledFeatures = [PostTypeConstants.Features.Status],
            Statuses = [new PostStatusEntity { Id = Guid.NewGuid(), Slug = status, Title = status }],
        };
        static MetaFieldEntity Field(PostTypeEntity type, string key, EMetaFieldType fieldType, bool isNullable = true) => new()
        {
            Id = Guid.NewGuid(), PostType = type, Key = key, Title = key, Type = fieldType, IsNullable = isNullable,
        };
        Dictionary<string, JsonNode> Values(Guid manufacturerId) => new()
        {
            [newPrice.Key] = JsonValue.Create(18.75m)!,
            [relation.Key] = JsonValue.Create(manufacturerId)!,
        };
    }

    [IntegrationFact]
    public async Task PostMedia_ReplaceClearAndDelete_ReadsValidatedFilesInCardAndGrid()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        await using var db = DbContext;
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = $"media_{_run}", Title = "Media" };
        var attachment = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "attachment", Title = "Attachment",
            Type = EMetaFieldType.File, IsNullable = true,
        };
        var cover = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "cover", Title = "Cover",
            Type = EMetaFieldType.Image, IsNullable = true,
        };
        var relatedFile = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "related_file", Title = "Related file",
            Type = EMetaFieldType.Relation, ModelName = "File", IsNullable = true,
        };
        var userId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken);
        var document = File("document", "pdf");
        var replacement = File("replacement", "pdf");
        var image = File("cover", "jpg");
        db.Files.AddRange(document, replacement, image);
        db.MetaFields.AddRange(attachment, cover, relatedFile);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var created = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = type.TypeName, Title = "Post with media",
            Meta = new Dictionary<string, JsonNode>
            {
                [attachment.Key] = JsonValue.Create(document.Id)!,
                [cover.Key] = JsonValue.Create(image.Id)!,
                [relatedFile.Key] = JsonValue.Create(document.Id)!,
            },
        }).ReceiveJson<PostJsonResponse>();
        FileId(created, attachment.Key).Should().Be(document.Id);
        FileId(created, cover.Key).Should().Be(image.Id);
        FileId(created, relatedFile.Key).Should().Be(document.Id);

        var update = new UpdatePostJsonRequest
        {
            Id = created.Id, ExpectedVersion = created.Version, Type = type.TypeName, Title = created.Title, Slug = created.Slug, Tags = [],
            Content = null, Status = null, Excerpt = null, LangCode = null,
            Meta = new Dictionary<string, JsonNode> { [attachment.Key] = JsonValue.Create(replacement.Id)! },
        };
        var updated = await client.Request("/api/PostJson").PutJsonAsync(update).ReceiveJson<PostJsonResponse>();
        FileId(updated, attachment.Key).Should().Be(replacement.Id);
        var invalid = await client.Request("/api/PostJson").AllowAnyHttpStatus().PutJsonAsync(update with
        {
            ExpectedVersion = updated.Version,
            Meta = new Dictionary<string, JsonNode> { [relatedFile.Key] = JsonValue.Create(Guid.NewGuid())! },
        });
        invalid.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await invalid.GetStringAsync());

        var query = new ListPostQueryRequest { MetaFields = [attachment.Key, cover.Key] };
        var url = client.Request("/api/Post/by-type", type.TypeName, "list/offset").AppendQueryParam(query);
        AppendGridFilters(url, [new() { Key = attachment.Key, Op = PostGridFilterOps.In, Values = [replacement.Id.ToString()] }]);
        var filtered = await url.GetJsonAsync<ListDataResult<PostListItemResponse>>();
        var row = filtered.Items.Should().ContainSingle().Subject;
        row.Id.Should().Be(created.Id);
        row.MetaColumns![attachment.Key].Should().NotBeNullOrEmpty();
        row.MetaColumns[cover.Key].Should().NotBeNullOrEmpty();

        await client.Request("/api/PostJson").PutJsonAsync(update with
        {
            ExpectedVersion = updated.Version,
            Meta = new Dictionary<string, JsonNode> { [attachment.Key] = new JsonArray() },
        });
        await client.Request("/api/Media", image.Id).DeleteAsync();
        await client.Request("/api/Media", document.Id).DeleteAsync();
        var detail = await client.Request("/api/PostJson", created.Id).GetJsonAsync<PostJsonResponse>();
        detail.Meta.GetValueOrDefault(attachment.Key).Should().BeNull();
        detail.Meta[cover.Key].Should().BeNull();
        detail.Meta[relatedFile.Key].Should().BeNull();
        (await url.GetJsonAsync<ListDataResult<PostListItemResponse>>()).Items.Should().BeEmpty();

        FileEntity File(string name, string extension) => new()
        {
            Id = Guid.NewGuid(), UserId = userId, FileName = $"{name}.{extension}", FileExt = extension,
            FilePhysicalPath = $"{_run}/{name}.{extension}", FileVirtualPath = $"/uploads/{_run}/{name}.{extension}",
        };

        static Guid FileId(PostJsonResponse post, string key) => ((JsonElement)post.Meta[key]!).GetProperty("id").GetGuid();
    }

    [IntegrationFact]
    public async Task PostChoices_RenameAndReplace_KeepsVariantIdsOrderAndGridFilters()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        await using var db = DbContext;
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = $"choices_{_run}", Title = "Choices" };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var state = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "state", Title = "State",
            Type = EMetaFieldType.Select, IsNullable = true,
            Variants = [new() { Id = first, Key = "draft", Title = "Draft" }],
        };
        var labels = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "labels", Title = "Labels",
            Type = EMetaFieldType.SelectMany, IsNullable = true,
            Variants = [new() { Id = first, Key = "alpha", Title = "Alpha" }, new() { Id = second, Key = "beta", Title = "Beta" }],
        };
        db.MetaFields.AddRange(state, labels);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var created = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = type.TypeName, Title = "Chosen variants",
            Meta = new Dictionary<string, JsonNode>
            {
                [state.Key] = JsonValue.Create(first)!,
                [labels.Key] = Choices(second, first, second),
            },
        }).ReceiveJson<PostJsonResponse>();
        var blank = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = type.TypeName, Title = "Empty choices",
        }).ReceiveJson<PostJsonResponse>();
        ChoiceIds(created).Should().Equal(second, first, second);
        (await StoredLabelsAsync()).Should().Equal(second, first, second);
        ((JsonElement)created.Meta[state.Key]!).GetProperty("id").GetGuid().Should().Be(first);

        await client.Request("/api/PostType").PutJsonAsync(_fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = type.Id, ExpectedVersion = type.Version, TypeName = type.TypeName, PostStatusList = [], EnabledFeatures = [], Disabled = false,
            MetaFields =
            [
                Definition(state, [Variant(first, "ready", "Ready")]),
                Definition(labels,
                [
                    Variant(first, "alpha", "Alpha"),
                    Variant(second, "renamed", "Renamed beta"),
                ]),
            ],
        });

        (await db.PostMetaValues.Where(value => value.PostId == created.Id && value.MetaFieldId == state.Id)
            .Select(value => value.StringShort).SingleAsync(cancellationToken)).Should().Be("ready");
        var match = (await GridAsync(
            new() { Key = state.Key, Op = PostGridFilterOps.Eq, Value = "ready" },
            new() { Key = labels.Key, Op = PostGridFilterOps.In, Values = [second.ToString()] }))
            .Items.Should().ContainSingle().Subject;
        match.Id.Should().Be(created.Id);
        match.MetaColumns![state.Key].Should().Be("Ready");
        match.MetaColumns![labels.Key].Should().Be("Renamed beta, Alpha, Renamed beta");
        (await GridAsync(new PostGridFilter { Key = state.Key, Op = PostGridFilterOps.Eq, Value = "draft" })).Items.Should().BeEmpty();
        (await GridAsync(new PostGridFilter { Key = labels.Key, Op = PostGridFilterOps.Empty }))
            .Items.Select(item => item.Id).Should().Equal(blank.Id);

        var update = new UpdatePostJsonRequest
        {
            Id = created.Id, ExpectedVersion = created.Version, Type = type.TypeName, Title = created.Title, Slug = created.Slug, Tags = [],
            Content = null, Excerpt = null, LangCode = null, Status = null,
            Meta = new Dictionary<string, JsonNode> { [labels.Key] = Choices(first, second) },
        };
        var updateResponse = await client.Request("/api/PostJson").AllowAnyHttpStatus().PutJsonAsync(update);
        updateResponse.StatusCode.Should().Be(StatusCodes.Status200OK, await updateResponse.GetStringAsync());
        var updated = await updateResponse.GetJsonAsync<PostJsonResponse>();
        ChoiceIds(updated).Should().Equal(first, second);
        (await StoredLabelsAsync()).Should().Equal(first, second);
        await client.Request("/api/PostJson").PutJsonAsync(update with
        {
            ExpectedVersion = updated.Version,
            Meta = new Dictionary<string, JsonNode> { [labels.Key] = Choices() },
        });
        (await StoredLabelsAsync()).Should().BeEmpty();
        (await GridAsync(new PostGridFilter { Key = labels.Key, Op = PostGridFilterOps.NotEmpty })).Items.Should().BeEmpty();

        UpdateMetaFieldRequest Definition(MetaFieldEntity field, UpdateMetaFieldVariantRequest[] variants)
            => _fixture.Create<UpdateMetaFieldRequest>() with
            {
                Id = field.Id, Key = field.Key, Title = field.Title, Type = (MetaFieldType)field.Type,
                IsNullable = true, IsMultiple = false, Variants = variants, Default = null, Options = null, ModelName = null,
            };

        Task<Guid[]> StoredLabelsAsync() => PostChoiceStorage.Query(db, type.Id, [labels.Id], [created.Id])
            .Select(item => item.VariantsIds).SingleAsync(cancellationToken);

        Task<ListDataResult<PostListItemResponse>> GridAsync(params PostGridFilter[] filters)
        {
            var url = client.Request("/api/Post/by-type", type.TypeName, "list/offset")
                .AppendQueryParam("MetaFields", new[] { state.Key, labels.Key });
            AppendGridFilters(url, filters);
            return url.GetJsonAsync<ListDataResult<PostListItemResponse>>();
        }

        Guid[] ChoiceIds(PostJsonResponse post) => ((JsonElement)post.Meta[labels.Key]!).EnumerateArray()
            .Select(value => value.GetProperty("id").GetGuid()).ToArray();

        static UpdateMetaFieldVariantRequest Variant(Guid id, string key, string title)
            => new() { Id = id, Key = key, Title = title, Tags = [], Value = 0, Disable = false };

        static JsonArray Choices(params Guid[] ids) => new(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
    }

    [IntegrationFact]
    public async Task SavePost_MultipleScalarValues_ReadsTypedListAndPreservesOrderAndDuplicates()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var marker = $"ScalarList-{_run}";
        await using var db = DbContext;
        var typeId = await db.PostTypes.Where(type => type.TypeName == "post")
            .Select(type => type.Id).SingleAsync(cancellationToken);
        var prices = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), Key = $"prices_{_run}", Title = "Prices", Type = EMetaFieldType.Decimal,
            IsMultiple = true, IsNullable = true, PostTypeId = typeId,
        };
        db.MetaFields.Add(prices);
        await db.SaveChangesAsync(cancellationToken);
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        var id = await CreatePostAsync(client, $"{marker} A", "draft", Values(100m, 120m, 100m));
        var blankId = await CreatePostAsync(client, $"{marker} B", "draft", null);
        var typed = await ReadStoredAsync();
        typed.Select(value => value.Decimal).Should().Equal(100m, 120m, 100m);
        typed.Select(value => value.Index).Should().Equal(0, 1, 2);

        // Only the typed list can satisfy the lower bound after this change.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE cms.post_scalar_list_values SET "decimal" = {600m} WHERE value_id = {typed[1].ValueId}
            """, cancellationToken);
        var post = await client.Request("/api/PostJson", id).GetJsonAsync<PostJsonResponse>();
        ((JsonElement)post.Meta[prices.Key]!).EnumerateArray().Select(value => value.GetDecimal())
            .Should().Equal(100m, 600m, 100m);

        var query = new ListPostQueryRequest
        {
            Search = marker, MetaFields = [prices.Key],
            Filters =
            [
                new() { Key = prices.Key, Op = PostGridFilterOps.Gte, Value = "500" },
                new() { Key = prices.Key, Op = PostGridFilterOps.Lte, Value = "105" },
            ],
        };
        var match = (await ListOffsetAsync(client, query)).Items.Should().ContainSingle().Subject;
        match.Id.Should().Be(id);
        match.MetaColumns![prices.Key].Should().Be("100");

        var update = new UpdatePostJsonRequest
        {
            Id = id, ExpectedVersion = post.Version, Title = post.Title, Slug = post.Slug, Type = "post", Tags = [],
            Content = null, Status = "draft", Excerpt = null, LangCode = null,
            Meta = Values(75.5m, 5m, 75.5m),
        };
        var updated = await client.Request("/api/PostJson").PutJsonAsync(update).ReceiveJson<PostJsonResponse>();
        ((JsonElement)updated.Meta[prices.Key]!).EnumerateArray().Select(value => value.GetDecimal())
            .Should().Equal(75.5m, 5m, 75.5m);
        (await ReadStoredAsync()).Select(value => value.Decimal).Should().Equal(75.5m, 5m, 75.5m);

        await client.Request("/api/PostJson").PutJsonAsync(update with { ExpectedVersion = updated.Version, Meta = Values() });
        (await ReadStoredAsync()).Should().BeEmpty();
        var empty = await ListOffsetAsync(client, query with { Filters = [new() { Key = prices.Key, Op = PostGridFilterOps.Empty }] });
        empty.Items.Select(item => item.Id).Should().BeEquivalentTo([id, blankId]);

        Dictionary<string, JsonNode> Values(params decimal[] values)
            => new() { [prices.Key] = new JsonArray(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray()) };

        Task<List<PostScalarStorage>> ReadStoredAsync()
            => PostScalarStorage.QueryList(db, typeId, [prices.Id], [id])
                .OrderBy(value => value.Index).ThenBy(value => value.ValueId).ToListAsync(cancellationToken);
    }

    [IntegrationFact]
    public async Task ListPost_MultiplePrices_AllowsDifferentValuesToMatchEachBound()
    {
        var client = AppFixture.GetClient();
        var marker = $"Prices-{_run}";
        var id = await CreatePostAsync(client, $"{marker} A", "draft", null);
        await CreatePostAsync(client, $"{marker} B", "draft", null);
        var db = AppFixture.MarsDbContext();
        var field = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), Key = $"prices_{_run}", Title = "Prices",
            Type = EMetaFieldType.Decimal, IsMultiple = true, IsNullable = true,
            PostTypeId = await db.Posts.Where(p => p.Id == id).Select(p => p.PostTypeId).SingleAsync(),
        };
        db.MetaFields.Add(field);
        await db.SavePostsWithMetaAsync(new[] { 100m, 600m }.Select((price, index) => new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), MetaFieldId = field.Id, PostId = id,
            Type = field.Type, Index = index, Decimal = price,
        }));
        db.ChangeTracker.Clear();
        AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>().InvalidateCompiledMetaMtoModels();

        PostGridFilter[] filters =
        [
            new() { Key = field.Key, Op = PostGridFilterOps.Gte, Value = "200" },
            new() { Key = field.Key, Op = PostGridFilterOps.Lte, Value = "499" },
        ];
        var offset = await ListOffsetAsync(client, new ListPostQueryRequest { Search = marker, Filters = filters });
        var page = await ListAsync(client, new TablePostQueryRequest { Search = marker, Filters = filters });
        offset.Items.Select(p => p.Id).Should().Equal(id);
        page.Items.Select(p => p.Id).Should().Equal(id);
    }

    [IntegrationFact]
    public async Task ListTable_StatusIn_FiltersByStatuses()
    {
        //Arrange
        var client = AppFixture.GetClient();
        _ = await AddFieldsAsync();

        var before = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = "status", Op = PostGridFilterOps.In, Values = ["draft"] }],
        });

        await CreatePostAsync(client, $"DraftOne {_run}", "draft", null);
        await CreatePostAsync(client, $"DraftTwo {_run}", "draft", null);
        await CreatePostAsync(client, $"Published {_run}", "publish", null);

        //Act
        var after = await ListAsync(client, new TablePostQueryRequest
        {
            PageSize = 50,
            Filters = [new PostGridFilter { Key = "status", Op = PostGridFilterOps.In, Values = ["draft"] }],
        });

        //Assert
        after.TotalCount.Should().Be(before.TotalCount + 2);
    }
}
