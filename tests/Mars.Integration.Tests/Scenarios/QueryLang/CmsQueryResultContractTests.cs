using System.Text.Json;
using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Core.Interfaces;
using Mars.Core.Models;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Nodes.Abstractions;
using Mars.Nodes.Abstractions.HttpModule;
using Mars.Nodes.Core;
using Mars.Nodes.Core.Implements.Nodes.Network;
using Mars.Nodes.Core.Nodes.Common;
using Mars.Nodes.Core.Nodes.Network;
using Mars.Nodes.Expressions;
using Mars.QueryLang.Services;
using Mars.Server.Abstractions.Models;
using Mars.Server.Contracts.Options;
using Mars.SiteEngine.Abstractions.Models;
using Mars.SiteEngine.Abstractions.Services;
using Mars.SiteEngine.Abstractions.Templators;
using Mars.SiteEngine.Abstractions.WebSite;
using Mars.SiteEngine.Abstractions.WebSite.Models;
using Mars.SiteEngine.Contracts.WebSite.Models;
using Mars.SiteEngine.Handlebars;
using Mars.SiteEngine.Scriban;
using Mars.Test.Common.Constants;
using Mars.WebApp.Nodes.Host.Nodes;
using Mars.WebApp.Nodes.Models.NodeEntityQuery;
using Mars.WebApp.Nodes.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Mars.Integration.Tests.Scenarios.QueryLang;

public class CmsQueryResultContractTests(ApplicationFixture appFixture) : ApplicationTests(appFixture)
{
    [IntegrationFact]
    public async Task Read_ProductPageBeforeAndAfterFieldRename_PreservesConsumerContract()
    {
        var ct = TestContext.Current.CancellationToken;
        using var adminScope = AppFixture.CreateCmsAdminScope();
        var admin = adminScope.ServiceProvider;
        var postTypes = admin.GetRequiredService<IPostTypeService>();
        var posts = admin.GetRequiredService<IPostRepository>();
        var price = Field("price", MetaFieldType.Int);
        var title = Field("title", MetaFieldType.String);
        var related = Field("related_post", MetaFieldType.Relation) with { ModelName = "Post" };
        var optional = Field("optional", MetaFieldType.Decimal);
        var red = Variant("red");
        var blue = Variant("blue");
        var labels = Field("labels", MetaFieldType.SelectMany) with { Variants = [red, blue] };
        var postType = await postTypes.Create(new()
        {
            TypeName = "Product", Title = "Product", Tags = [], PostStatusList = [], EnabledFeatures = [],
            Disabled = false, Visibility = PostTypeVisibility.Public, MetaFields = [price, title, related, optional, labels],
        }, ct);
        var targetId = await posts.Create(Post("post", "Target", []), ct);
        var prices = new Dictionary<Guid, int>();
        for (var value = 99; value <= 110; value++)
        {
            var values = new List<ModifyMetaValueDetailQuery>
            {
                ModifyMetaValueDetailQuery.GetBlank(price) with { Int = value },
                ModifyMetaValueDetailQuery.GetBlank(title) with { StringShort = "Metadata title" },
            };
            if (value != 109)
            {
                values.Add(ModifyMetaValueDetailQuery.GetBlank(related) with { ModelId = targetId });
                values.Add(ModifyMetaValueDetailQuery.GetBlank(labels) with { VariantsIds = [blue.Id, red.Id] });
            }
            var id = await posts.Create(Post("Product", $"Item {value}", values) with
            {
                Id = Guid.Parse($"00000000-0000-0000-0000-{value:000000000000}"),
            }, ct);
            prices.Add(id, value);
        }

        using var readScope = AppFixture.ServiceProvider.CreateScope();
        var services = readScope.ServiceProvider;
        var locator = services.GetRequiredService<IMetaModelTypesLocator>();
        var queryLang = services.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
        var repository = services.GetRequiredService<IPostQueryRepository>();
        var page = (await repository.ReadAsync("Product", prices.Keys.ToArray(), ct))
            .Where(post => prices[post.Id] >= 100)
            .OrderBy(post => post.Id).Take(10).ToArray();
        page.Select(post => prices[post.Id]).Should().Equal(Enumerable.Range(100, 10));
        var target = (await repository.ReadAsync(null, [targetId], ct, includeMeta: false)).Single();
        var expected = string.Concat(page.Select(post =>
            $"[{post.Title}|Metadata title|{prices[post.Id]}|{(prices[post.Id] == 109 ? "none" : target.Title)}]"));

        await CheckPage(price.Key);

        const string newKey = "sale_price";
        await postTypes.Update(new()
        {
            Id = postType.Id, ExpectedVersion = postType.Version, TypeName = postType.TypeName, Title = postType.Title,
            Tags = postType.Tags, PostStatusList = postType.PostStatusList, EnabledFeatures = postType.EnabledFeatures,
            Disabled = postType.Disabled, Visibility = postType.Visibility,
            MetaFields = postType.MetaFields.Select(field => field.Id == price.Id ? field with { Key = newKey } : field).ToArray(),
        }, ct);

        await CheckPage(newKey, retiredKey: price.Key);
        var oldQuery = () => queryLang.Handle(ProductQuery(price.Key), new(), ct);
        await oldQuery.Should().ThrowAsync<NotSupportedException>().WithMessage("*price*");

        async Task CheckPage(string priceKey, string? retiredKey = null)
        {
            var resultPage = (await queryLang.Handle(ProductQuery(priceKey), new(), ct))
                .Should().BeAssignableTo<IEnumerable<PostQueryRow>>().Which.ToArray();
            resultPage.Select(row => row.Post.Id).Should().Equal(page.Select(post => post.Id));
            resultPage.Select(row => row.Fields[priceKey]).Should().Equal(page.Select(post => (object)prices[post.Id]));
            if (retiredKey is not null)
                resultPage.Should().OnlyContain(row => !row.Fields.ContainsKey(retiredKey));

            CheckTemplates(services, priceKey, expected, ct);
            foreach (var mode in new[] { NodeExpressionInput.String, NodeExpressionInput.Builder })
            {
                var result = await ReadNode(services, locator, mode, priceKey, ct);
                var rows = result.Msg.Payload.Should().BeAssignableTo<IEnumerable<PostQueryRow>>().Which.ToArray();
                result.Msg.Payload.Should().BeAssignableTo<IEnumerable<IHasId>>();
                rows.Select(row => row.Post.Id).Should().Equal(page.Select(post => post.Id));
                var linkedRow = rows.First(row => prices[row.Post.Id] != 109);
                linkedRow.Fields["labels"].Should().BeOfType<MetaFieldVariantDto[]>().Which.Select(variant => variant.Key).Should().Equal("red", "blue");
                linkedRow.Fields["optional"].Should().BeNull();
                rows[^1].Fields["labels"].Should().BeOfType<MetaFieldVariantDto[]>().Which.Should().BeEmpty();
                var linked = new NodeMsg { Payload = linkedRow };
                Resolve(result.Scope, linked, $"msg.Payload.{priceKey}").Should().Be(prices[linkedRow.Post.Id]);
                Resolve(result.Scope, linked, "msg.Payload.related_post.Title").Should().Be("Target");
                Resolve(result.Scope, linked, $"msg.{priceKey}").Should().Be(prices[linkedRow.Post.Id]);
                Resolve(result.Scope, linked, "msg.related_post.Title").Should().Be("Target");
                Resolve(result.Scope, linked, "msg.Payload.title").Should().Be("Metadata title");
                Resolve(result.Scope, result.Msg, $"msg.Payload[0].{priceKey} + 1").Should().Be(101);
                Resolve(result.Scope, result.Msg, "msg.Payload[0].related_post.Title").Should().Be("Target");
                Resolve(result.Scope, result.Msg, "msg.Payload[9].related_post").Should().BeNull();
                await CheckHttpResponse(result.Scope, result.Msg, page, prices, targetId, priceKey, retiredKey, ct);
            }
        }
    }

    private static string ProductQuery(string priceKey) => $"Product.Where({PriceFilter(priceKey)}).Take(10)";

    private static string PriceFilter(string priceKey) => $"{priceKey} >= 100";

    private static MetaFieldDto Field(string key, MetaFieldType type) => new()
    {
        Id = Guid.NewGuid(), Key = key, Title = key, Type = type, IsNullable = true, Variants = [],
        MaxValue = null, MinValue = null, Description = "", IsMultiple = false, Default = null,
        Options = null, Order = 0, Tags = [], Hidden = false, Disabled = false, ModelName = null,
    };

    private static MetaFieldVariantDto Variant(string key) => new()
    {
        Id = Guid.NewGuid(), Key = key, Title = key, Tags = [], Value = 0, Disable = false,
    };

    private static CreatePostQuery Post(string type, string title, IReadOnlyCollection<ModifyMetaValueDetailQuery> values) => new()
    {
        Title = title, Type = type, Slug = title.Replace(' ', '-').ToLowerInvariant(), UserId = UserConstants.TestUserId,
        Tags = [], Status = null, Content = null, Excerpt = null, LangCode = "", CategoryIds = [], MetaValues = values,
    };

    private static void CheckTemplates(IServiceProvider services, string priceKey, string expected, CancellationToken ct)
    {
        var handlebars = """
            {{#context}}
            products = ef.QUERY
            {{/context}}
            {{#each products}}[{{Title}}|{{title}}|{{PRICE_KEY}}|{{#if related_post}}{{related_post.Title}}{{else}}none{{/if}}]{{/each}}
            """.Replace("QUERY", ProductQuery(priceKey), StringComparison.Ordinal)
                .Replace("PRICE_KEY", priceKey, StringComparison.Ordinal);
        var scriban = """
            {{ context 'products = ef.QUERY' }}
            {{ for item in products }}[{{ item.Title }}|{{ item.title }}|{{ item.PRICE_KEY }}|{{ if item.related_post }}{{ item.related_post.Title }}{{ else }}none{{ end }}]{{ end }}
            """.Replace("QUERY", ProductQuery(priceKey), StringComparison.Ordinal)
                .Replace("PRICE_KEY", priceKey, StringComparison.Ordinal);

        Render(new HandlebarsRenderEngineFactory(), services, handlebars, ct).Should().Be(expected);
        Render(new ScribanRenderEngineFactory(), services, scriban, ct).Should().Be(expected);
    }

    private static string Render(IWebRenderEngineFactory factory, IServiceProvider services, string body, CancellationToken ct)
    {
        var appFront = new MarsAppFront { Configuration = new AppFrontSettingsCfg { Path = "." }, Features = new() };
        var template = new WebSiteTemplate(
        [
            new WebSitePart(WebSitePartType.Root, "_root", "_root", "", "@Body", new Dictionary<string, string>(), null),
            new WebSitePart(WebSitePartType.Page, "index", "index", "", body, new Dictionary<string, string> { ["page"] = "/" }, null),
        ]);
        var request = new WebClientRequest(new Uri("http://localhost"));
        var renderParam = new RenderParam { OnlyBody = true, UseCache = false };
        var page = new PageRenderContext
        {
            Request = request, SiteSettings = new SiteSettings(), RenderParam = renderParam,
            User = null, IsDevelopment = true, TemplateContextVariables = [],
        };
        var context = new RenderEngineRenderRequestContext(request, appFront, template, template.IndexPage, page, renderParam);
        var output = factory.Create(appFront, services).RenderPage(context, services, ct);
        page.Errors.Should().BeEmpty();
        return output.Trim();
    }

    private static async Task<(IRuntimeNodeScope Scope, NodeMsg Msg)> ReadNode(
        IServiceProvider services, IMetaModelTypesLocator locator, NodeExpressionInput mode, string priceKey, CancellationToken ct)
    {
        var scope = Substitute.For<IRuntimeNodeScope>();
        scope.ServiceProvider.Returns(services);
        var node = new AppEntityReadNode
        {
            Expression = ProductQuery(priceKey), ExpressionInput = mode,
            Query = new NodeEntityQueryRequestModel
            {
                EntityName = "Product",
                CallChains =
                [
                    new() { MethodName = "Where", Parameters = [PriceFilter(priceKey)] },
                    new() { MethodName = "Take", Parameters = ["10"] },
                ],
            },
        };
        var msg = new NodeMsg();
        NodeMsg? next = null;
        await new AppEntityReadNodeImpl(node, scope, locator).Execute(msg, (value, _) => next = value, Parameters(ct));
        next.Should().BeSameAs(msg);
        var request = msg.Get<AppEntityReadRequestInfo>()!;
        request.Expression.Should().Be(ProductQuery(priceKey));
        request.EntityUri.ToString().Should().Be("/Post/Product");
        return (scope, msg);
    }

    private static object? Resolve(IRuntimeNodeScope scope, NodeMsg msg, string expression)
        => new ExpressionRunner().Resolve(InputValueKind.Expression, expression, "", new ExpressionScope(scope, msg),
            new HttpResponseNode(), "consumer");

    private static async Task CheckHttpResponse(IRuntimeNodeScope scope, NodeMsg msg, PostQueryModel[] expected,
        Dictionary<Guid, int> prices, Guid targetId, string priceKey, string? retiredKey, CancellationToken ct)
    {
        using var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Response.Body = body;
        using var request = new HttpInNodeHttpRequestContext(context, new HttpCatchRegister("GET", "/", "test"), null);
        msg.Add(request);
        await new HttpResponseNodeImpl(new HttpResponseNode(), scope).Execute(msg, (_, _) => { }, Parameters(ct));
        using var json = JsonDocument.Parse(body.ToArray());
        var rows = json.RootElement.EnumerateArray().ToArray();
        rows.Select(row => row.GetProperty("title").GetString()).Should().Equal(expected.Select(row => row.Title));
        rows[0].TryGetProperty("Title", out _).Should().BeFalse();
        rows[0].EnumerateObject().Should().ContainSingle(property => property.Name == "title");
        if (retiredKey is not null)
            rows.SelectMany(row => row.EnumerateObject()).Should().NotContain(property => property.Name == retiredKey);
        rows.Select(row => row.GetProperty(priceKey).GetInt32()).Should().Equal(expected.Select(row => prices[row.Id]));
        rows.Single(row => row.GetProperty(priceKey).GetInt32() == 109).GetProperty("related_post").ValueKind.Should().Be(JsonValueKind.Null);
        var linked = rows.First(row => row.GetProperty(priceKey).GetInt32() != 109);
        linked.GetProperty("related_postId").GetGuid().Should().Be(targetId);
        linked.GetProperty("related_post").GetProperty("title").GetString().Should().Be("Target");
    }

    private static ExecutionParameters Parameters(CancellationToken ct) => new(Guid.NewGuid(), Guid.NewGuid(), 0, ct, 0);
}
