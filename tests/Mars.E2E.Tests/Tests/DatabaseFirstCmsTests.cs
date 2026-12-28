using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.E2E.Tests.Fixtures;
using Mars.Integration.Tests.Attributes;
using Mars.SiteEngine.Abstractions.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Mars.E2E.Tests.Tests;

public class DatabaseFirstCmsTests(E2EServerFixture appFixture) : BaseE2ETests(appFixture)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override bool Headless => true;

    [E2EFact]
    public async Task EditProduct_AddPriceAfterCreation_UpdatesGridAndTemplate()
    {
        Page.SetDefaultTimeout(15000);
        using var client = AppFixture.GetClient();
        var manufacturerType = await CreateTypeAsync("Производитель", "manufacturer");
        var productType = await CreateTypeAsync("Товар", "product");

        await OpenTypeAsync(productType);
        var manufacturerField = await AddFieldAsync("Производитель", "manufacturer");
        await SelectFieldTypeAsync(manufacturerField, "Связь", "Связь");
        await manufacturerField.GetByRole(AriaRole.Combobox, new() { Name = "Тип связи", Exact = true }).ClickAsync();
        await manufacturerField.Locator("fluent-option[value='Post.manufacturer']").ClickAsync();
        await SaveAsync("PostType", "PUT", 200);
        var productSchema = await client.Request($"api/PostType/{productType.Id}").GetJsonAsync<PostTypeDetailResponse>();
        var manufacturerDefinition = productSchema.MetaFields.Should().ContainSingle(field => field.Key == "manufacturer").Subject;
        manufacturerDefinition.Type.Should().Be(MetaFieldType.Relation);
        manufacturerDefinition.ModelName.Should().Be("Post.manufacturer");

        var manufacturer = await CreatePostAsync(manufacturerType.TypeName, "Acme", "acme");
        var otherManufacturer = await CreatePostAsync(manufacturerType.TypeName, "Other", "other");
        var first = await CreatePostAsync(productType.TypeName, "A drill", "drill", manufacturer);
        var second = await CreatePostAsync(productType.TypeName, "B saw", "saw", manufacturer);
        var outOfRange = await CreatePostAsync(productType.TypeName, "C hammer", "hammer", manufacturer);
        var otherProduct = await CreatePostAsync(productType.TypeName, "D plane", "plane", otherManufacturer);

        await OpenTypeAsync(productType);
        var priceField = await AddFieldAsync("Цена", "price");
        await SelectFieldTypeAsync(priceField, "Числовые", "Дробное");
        await SaveAsync("PostType", "PUT", 200);

        await SetPriceAsync(first, "240");
        var priceUpdate = await SetPriceAsync(first, "245");
        await SetPriceAsync(second, "210");
        await SetPriceAsync(outOfRange, "501");
        await SetPriceAsync(otherProduct, "220");

        var card = await client.Request($"api/Post/{first.Id}").GetJsonAsync<PostDetailResponse>();
        card.MetaValues["price"].Single().Value!.ToString().Should().Be("245");
        card.MetaValues["manufacturer"].Single().Value!.ToString().Should().Be(manufacturer.Id.ToString());

        var submitted = JsonSerializer.Deserialize<UpdatePostRequest>(priceUpdate.Request.PostData!, JsonOptions);
        var stale = await client.Request("api/Post").AllowAnyHttpStatus().PutJsonAsync(submitted);
        stale.StatusCode.Should().Be(460);
        using var guest = AppFixture.GetClient(isAnonymous: true);
        var denied = await guest.Request("api/Post").AllowAnyHttpStatus().PutJsonAsync(submitted);
        denied.StatusCode.Should().Be(401);
        var blockedDelete = await client.Request("api/Post", manufacturer.Id)
            .AllowAnyHttpStatus().DeleteAsync();
        blockedDelete.StatusCode.Should().Be(400);

        var afterRejectedWrites = await client.Request("api/Post", first.Id).GetJsonAsync<PostDetailResponse>();
        afterRejectedWrites.Version.Should().Be(card.Version);
        afterRejectedWrites.MetaValues["price"].Single().Value!.ToString().Should().Be("245");

        var firstPage = await ReadGridAsync(0);
        var secondPage = await ReadGridAsync(1);
        firstPage.Items.Select(item => item.Id).Should().Equal(second.Id);
        secondPage.Items.Select(item => item.Id).Should().Equal(first.Id);
        firstPage.Items.Single().MetaColumns!["manufacturer"].Should().Be(manufacturer.Title);
        secondPage.Items.Single().MetaColumns!["price"].Should().Be("245");
        firstPage.TotalCount.Should().Be(2);
        secondPage.TotalCount.Should().Be(2);
        firstPage.HasMoreData.Should().BeTrue();
        secondPage.HasMoreData.Should().BeFalse();

        var files = AppFixture.ServiceProvider.GetRequiredService<IFrontFilesService>();
        const string templatePath = "pages/database_first_product.hbs";
        files.SaveFile("admin", templatePath, """
            @page "/database-first-product"

            {{#context}}
            products = ef.product.Where(post.price>=240).Where(post.price<=250).ToList()
            {{/context}}
            {{#each products}}<p>{{Title}}: {{price}}</p>{{/each}}
            """);
        try
        {
            var html = await client.Request("/api/AdminFront/RenderByPath")
                .AppendQueryParam("path", "/database-first-product")
                .GetStringAsync();
            html.Should().Contain("<p>A drill: 245</p>").And.NotContain("B saw");
        }
        finally
        {
            files.Delete("admin", templatePath);
        }

        async Task<ListDataResult<PostListItemResponse>> ReadGridAsync(int skip) =>
            await client.Request("api/Post/by-type/product/list/offset")
                .AppendQueryParam(new { Skip = skip, Take = 1, Sort = PostTypeGridConstants.MetaSortPrefix + "price", MetaFields = new[] { "price", "manufacturer" } })
                .AppendQueryParam("Filters[0].Key", "price")
                .AppendQueryParam("Filters[0].Op", PostGridFilterOps.Gte)
                .AppendQueryParam("Filters[0].Value", "200")
                .AppendQueryParam("Filters[1].Key", "price")
                .AppendQueryParam("Filters[1].Op", PostGridFilterOps.Lte)
                .AppendQueryParam("Filters[1].Value", "500")
                .AppendQueryParam("Filters[2].Key", "manufacturer")
                .AppendQueryParam("Filters[2].Op", PostGridFilterOps.In)
                .AppendQueryParam("Filters[2].Values[0]", manufacturer.Id)
                .GetJsonAsync<ListDataResult<PostListItemResponse>>();
    }

    private async Task<PostTypeSummaryResponse> CreateTypeAsync(string title, string typeName)
    {
        await Page.GotoAsync($"{BaseUrl}/dev/EditPostType");
        await Page.GetByRole(AriaRole.Textbox, new() { Name = "TypeName", Exact = true }).FillAsync(typeName);
        await Page.Locator(".edit-container__fields input").First.FillAsync(title);
        return await ReadAsync<PostTypeSummaryResponse>(await SaveAsync("PostType", "POST", 201));
    }

    private Task OpenTypeAsync(PostTypeSummaryResponse type) =>
        Page.GotoAsync($"{BaseUrl}/dev/EditPostType/{type.Id}");

    private async Task<ILocator> AddFieldAsync(string title, string key)
    {
        var fields = Page.Locator(".card").Filter(new() { Has = Page.GetByText("Meta fields", new() { Exact = true }) });
        await fields.GetByText("Добавить", new() { Exact = true }).ClickAsync();
        var field = fields.Locator(".field-definition").Last;
        await field.Locator(".card-header strong").ClickAsync();
        var inputs = field.Locator(".card-body .row").First.Locator("fluent-text-input input");
        await inputs.Nth(0).FillAsync(title);
        await inputs.Nth(0).PressAsync("Tab");
        await inputs.Nth(1).FillAsync(key);
        await inputs.Nth(1).PressAsync("Tab");
        return field;
    }

    private async Task SelectFieldTypeAsync(ILocator field, string group, string label)
    {
        await field.Locator("d-grouped-select-dropdown fluent-button").ClickAsync();
        var groupItem = Page.GetByRole(AriaRole.Menuitem, new() { Name = group, Exact = true });
        await groupItem.ClickAsync();
        await Page.Locator("fluent-menu-list[slot='submenu']:popover-open > fluent-menu-item")
            .Filter(new() { HasTextRegex = new Regex($@"\s{Regex.Escape(label)}\s*$") }).ClickAsync();
    }

    private async Task<PostDetailResponse> CreatePostAsync(string type, string title, string slug, PostDetailResponse? manufacturer = null)
    {
        await Page.GotoAsync($"{BaseUrl}/dev/EditPost/{type}");
        await PostField("title").FillAsync(title);
        await PostField("slug").FillAsync(slug);
        if (manufacturer is not null)
        {
            var field = Page.Locator("[data-key='manufacturer']");
            await field.Locator("fluent-button:has-text('Выбрать')").ClickAsync();
            await Page.Locator(".d-metavalue-relation-select-dialog__list-item")
                .Filter(new() { HasText = manufacturer.Title }).ClickAsync();
            await field.Locator("fluent-button:has-text('Заменить')").WaitForAsync();
        }
        var created = await ReadAsync<PostDetailResponse>(await SaveAsync("Post", "POST", 201));
        if (manufacturer is not null)
            created.MetaValues["manufacturer"].Single().Value!.ToString().Should().Be(manufacturer.Id.ToString());
        return created;
    }

    private async Task<IResponse> SetPriceAsync(PostDetailResponse post, string price)
    {
        await Page.GotoAsync($"{BaseUrl}/dev/EditPost/product/{post.Id}");
        await PostField("price").FillAsync(price);
        await PostField("price").PressAsync("Tab");
        return await SaveAsync("Post", "PUT", 200);
    }

    private ILocator PostField(string key) => Page.Locator($"[data-key='{key}'] input").First;

    private async Task<IResponse> SaveAsync(string controller, string method, int expectedStatus)
    {
        var response = await Page.RunAndWaitForResponseAsync(
            () => Page.Locator("fluent-button[type='submit']").ClickAsync(),
            result => new Uri(result.Url).AbsolutePath.Equals($"/api/{controller}", StringComparison.OrdinalIgnoreCase)
                      && result.Request.Method == method);
        response.Status.Should().Be(expectedStatus, await response.TextAsync());
        return response;
    }

    private static async Task<T> ReadAsync<T>(IResponse response) =>
        JsonSerializer.Deserialize<T>(await response.TextAsync(), JsonOptions)
        ?? throw new InvalidOperationException($"Empty {typeof(T).Name} response");
}
