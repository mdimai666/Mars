using System.Text.Json.Nodes;
using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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

        // За пределами выборки маршруты возвращают разные значения из Empty().
        var empty = await Offset(4);
        var page3 = await ListAsync(client, query with { Page = 3 });
        empty.Items.Should().BeEmpty();
        empty.HasMoreData.Should().BeFalse();
        empty.TotalCount.Should().Be(0);
        page3.Items.Should().BeEmpty();
        page3.HasMoreData.Should().BeFalse();
        page3.TotalCount.Should().BeNull();
        page3.TotalPages.Should().BeNull();
        page3.Page.Should().Be(1);
        page3.PageSize.Should().Be(BasicListQuery.DefaultPageSize);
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
        db.PostMetaValues.AddRange(new[] { 100m, 600m }.Select((price, index) => new PostMetaValueEntity
        {
            Id = Guid.NewGuid(), MetaFieldId = field.Id, PostId = id,
            Type = field.Type, Index = index, Decimal = price,
        }));
        await db.SaveChangesAsync();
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
