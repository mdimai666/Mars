using AutoFixture;
using FluentAssertions;
using Flurl.Http;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostJsons;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Cms.Host.Controllers;
using Mars.Contracts.Common;
using Mars.Data.Entities;
using Mars.Data.Repositories;
using Mars.Data.Repositories.Helpers;
using Mars.Forms.Contracts;
using Mars.Integration.Tests.Attributes;
using Mars.Integration.Tests.Common;
using Mars.Integration.Tests.Extensions;
using Mars.Test.Common.Constants;
using Mars.Test.Common.FixtureCustomizes;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mars.Integration.Tests.Controllers.PostTypes;

/// <seealso cref="PostTypeController.Update(Guid, UpdatePostTypeRequest, CancellationToken)"/>
public class UpdatePostTypeTests : ApplicationTests
{
    const string _apiUrl = "/api/PostType";

    public UpdatePostTypeTests(ApplicationFixture appFixture) : base(appFixture)
    {
    }

    [IntegrationFact]
    public async Task UpdatePostType_RenamesTypeAndEditsField_RefreshesPublicCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = AppFixture.GetClient();
        var catalog = AppFixture.ServiceProvider.GetRequiredService<IMetaModelTypesLocator>();
        const string oldName = "catalogproduct";
        const string newName = "renamedproduct";
        catalog.GetPostTypeByName(oldName).Should().BeNull();

        var field = _fixture.Create<CreateMetaFieldRequest>() with
        {
            Id = Guid.NewGuid(), Key = "price", Title = "Price", Type = MetaFieldType.Int,
            IsNullable = true, IsMultiple = false, ModelName = null, Options = null, Variants = null,
            Default = null, MinValue = null, MaxValue = null,
        };
        var create = new CreatePostTypeRequest
        {
            Id = Guid.NewGuid(), TypeName = oldName, Title = "Catalog product", Tags = [],
            PostStatusList = [], EnabledFeatures = [], Disabled = false, Visibility = PostTypeVisibility.Public,
            MetaFields = [field],
        };
        var created = await client.Request(_apiUrl).PostJsonAsync(create, cancellationToken: ct)
            .CatchUserActionError().ReceiveJson<PostTypeSummaryResponse>();
        var original = catalog.GetPostTypeByName(oldName);
        original.Should().NotBeNull();
        original!.MetaFields.Should().ContainSingle().Which.Key.Should().Be("price");
        catalog.GetPostTypeById(created.Id).Should().BeSameAs(original);

        var edit = new UpdatePostTypeRequest
        {
            Id = created.Id, ExpectedVersion = original.Version, TypeName = newName, Title = create.Title, Tags = [],
            PostStatusList = [], EnabledFeatures = [], Disabled = false, Visibility = PostTypeVisibility.Public,
            MetaFields =
            [
                new()
                {
                    Id = field.Id, Key = "sale_price", Title = field.Title, Type = MetaFieldType.Long,
                    IsNullable = true, IsMultiple = false, ModelName = null, Options = null, Variants = null,
                    Default = null, MinValue = null, MaxValue = null, Description = "", Order = 0, Tags = [],
                    Hidden = false, Disabled = false,
                },
            ],
        };
        await client.Request(_apiUrl).PutJsonAsync(edit, cancellationToken: ct).CatchUserActionError();

        catalog.GetPostTypeByName(oldName).Should().BeNull();
        var updated = catalog.GetPostTypeByName(newName);
        updated.Should().NotBeNull();
        updated!.MetaFields.Should().ContainSingle().Which.Should().Match<Mars.Cms.Abstractions.Dto.MetaFields.MetaFieldDto>(
            item => item.Id == field.Id && item.Key == "sale_price" && item.Type == MetaFieldType.Long);
        catalog.GetPostTypeById(created.Id).Should().BeSameAs(updated);
    }

    [IntegrationFact]
    public async Task UpdatePostType_AuthenticatedNonAdmin_RejectsSchemaChange()
    {
        var db = DbContext;
        var user = _fixture.Create<UserEntity>();
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var type = await db.PostTypes.AsNoTracking().FirstAsync(item => item.TypeName == "post");
        using var client = AppFixture.GetClientForUser(user.Id);
        var request = _fixture.Create<UpdatePostTypeRequest>() with { Id = type.Id, TypeName = type.TypeName, MetaFields = [] };

        var result = await client.Request(_apiUrl).AllowAnyHttpStatus().PutJsonAsync(request);

        result.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await db.PostTypes.AsNoTracking().Where(item => item.Id == type.Id).Select(item => item.Version).SingleAsync())
            .Should().Be(type.Version);
    }

    [IntegrationFact]
    public async Task UpdatePresentation_PostgresAccessDenials_MapsOnlyCmsAccessToForbidden()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = DbContext;
        var typeId = await db.PostTypes.Where(item => item.TypeName == "post").Select(item => item.Id).SingleAsync(ct);
        using var client = AppFixture.GetClient();
        var request = new UpdatePostTypePresentationRequest { Id = typeId, ListViewTemplate = "" };
        var url = client.Request(_apiUrl, "presentation", "update").AllowAnyHttpStatus();
        (await url.PutJsonAsync(request, cancellationToken: ct)).StatusCode.Should().Be(StatusCodes.Status200OK);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM core.user_roles
            WHERE user_id = {UserConstants.TestUserId}
              AND role_id IN (SELECT id FROM core.roles WHERE name = 'Admin')
            """, ct);
        var denied = await url.PutJsonAsync(request, cancellationToken: ct);
        denied.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        (await denied.GetJsonAsync<UserActionResult>()).Message.Should().Be("Forbidden");

        await db.Database.ExecuteSqlRawAsync(
            "REVOKE EXECUTE ON FUNCTION cms.update_post_type_presentation(jsonb, uuid, text, jsonb, jsonb) FROM mars_test_runtime", ct);
        try
        {
            var misconfigured = await url.PutJsonAsync(request, cancellationToken: ct);
            misconfigured.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                "GRANT EXECUTE ON FUNCTION cms.update_post_type_presentation(jsonb, uuid, text, jsonb, jsonb) TO mars_test_runtime", ct);
        }
    }

    [IntegrationFact]
    public async Task UpdatePostType_ConcurrentEditsFromSameVersion_RejectsOneEdit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = DbContext;
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "concurrent-product", Title = "Product" };
        db.PostTypes.Add(type);
        await db.SaveChangesAsync(cancellationToken);

        using var firstEditor = AppFixture.GetClient();
        using var secondEditor = AppFixture.GetClient();
        var openedType = await firstEditor.Request(_apiUrl, type.Id).GetJsonAsync<PostTypeDetailResponse>();
        var firstEdit = new UpdatePostTypeRequest
        {
            Id = type.Id,
            Title = "First edit",
            TypeName = type.TypeName,
            ExpectedVersion = openedType.Version,
            Tags = [],
            EnabledFeatures = [],
            PostStatusList = [],
            MetaFields = [],
            Visibility = PostTypeVisibility.Public,
            Disabled = false,
        };
        var secondEdit = firstEdit with { Title = "Second edit" };

        var withoutVersion = await firstEditor.Request(_apiUrl).AllowAnyHttpStatus()
            .PutJsonAsync(firstEdit with { ExpectedVersion = null }, cancellationToken: cancellationToken);
        withoutVersion.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var responses = await Task.WhenAll(
            firstEditor.Request(_apiUrl).AllowAnyHttpStatus().PutJsonAsync(firstEdit, cancellationToken: cancellationToken),
            secondEditor.Request(_apiUrl).AllowAnyHttpStatus().PutJsonAsync(secondEdit, cancellationToken: cancellationToken));

        responses.Select(response => response.StatusCode).Should().BeEquivalentTo([StatusCodes.Status200OK, 460]);
        var saved = await firstEditor.Request(_apiUrl, type.Id).GetJsonAsync<PostTypeDetailResponse>();
        saved.Title.Should().Be(responses[0].StatusCode == StatusCodes.Status200OK ? firstEdit.Title : secondEdit.Title);
        saved.Version.Should().NotBe(openedType.Version);

        var staleDelete = await secondEditor.Request(_apiUrl, type.Id)
            .SetQueryParam("expectedVersion", openedType.Version).AllowAnyHttpStatus()
            .DeleteAsync(cancellationToken: cancellationToken);
        staleDelete.StatusCode.Should().Be(460, await staleDelete.GetStringAsync());
        (await firstEditor.Request(_apiUrl, type.Id).GetJsonAsync<PostTypeDetailResponse>()).Version.Should().Be(saved.Version);
    }

    [IntegrationFact]
    public async Task UpdatePostType_ChangeOptionalScalarField_PreservesProductAndColumnName()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var db = AppFixture.MarsDbContext();
        var postType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var product = new PostEntity
        {
            Id = Guid.NewGuid(),
            PostType = postType,
            Slug = "test-product",
            Title = "Test product",
            UserId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken),
        };
        db.Posts.Add(product);
        await db.SaveChangesAsync(cancellationToken);

        var price = _fixture.Create<UpdateMetaFieldRequest>() with
        {
            Id = Guid.NewGuid(),
            Key = "price",
            Title = "Price",
            Type = MetaFieldType.Decimal,
            IsNullable = true,
            IsMultiple = false,
            ModelName = null,
            Options = null,
            Variants = null,
            Default = null,
            MinValue = null,
            MaxValue = null,
        };
        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = postType.Id,
            ExpectedVersion = postType.Version,
            TypeName = postType.TypeName,
            MetaFields = [price],
            PostStatusList = [],
        };

        await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError();

        var tableName = $"post_type_{postType.Id:N}";
        var columnName = $"field_{price.Id:N}";
        await AssertStorageAsync("numeric", 2);

        var renamedPrice = price with { Key = "sale_price" };
        var versionBeforeRename = (await client.Request(_apiUrl, postType.Id).GetJsonAsync<PostTypeDetailResponse>()).Version;
        await client.Request(_apiUrl)
                    .PutJsonAsync(request with { MetaFields = [renamedPrice], ExpectedVersion = versionBeforeRename })
                    .CatchUserActionError();

        var stale = await client.Request(_apiUrl).AllowAnyHttpStatus()
            .PutJsonAsync(request with { MetaFields = [], ExpectedVersion = versionBeforeRename });
        stale.StatusCode.Should().Be(460, await stale.GetStringAsync());
        (await client.Request(_apiUrl, postType.Id).GetJsonAsync<PostTypeDetailResponse>()).Version
            .Should().NotBe(versionBeforeRename);

        (await db.MetaFields.AsNoTracking().SingleAsync(field => field.Id == price.Id, cancellationToken))
            .Key.Should().Be("sale_price");
        (await db.Posts.AsNoTracking().SingleAsync(post => post.Id == product.Id, cancellationToken))
            .Title.Should().Be(product.Title);
        await AssertStorageAsync("numeric", 2);

        await client.Request(_apiUrl)
                    .PutJsonAsync(request with { MetaFields = [renamedPrice with { Type = MetaFieldType.Int }],
                        ExpectedVersion = (await client.Request(_apiUrl, postType.Id).GetJsonAsync<PostTypeDetailResponse>()).Version })
                    .CatchUserActionError();
        await AssertStorageAsync("integer", 3);

        // Both identifiers contain only fixed prefixes and GUID hex digits.
        const int storedPrice = 125;
        var error = await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.MetaFields.Where(field => field.Id == price.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(field => field.IsNullable, false), cancellationToken));
        error.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        await AssertStorageAsync("integer", 3);
        var updatePrice = $"UPDATE cms.{tableName} SET {columnName} = {{1}} WHERE post_id = {{0}}";
        (await db.Database.ExecuteSqlRawAsync(updatePrice, [product.Id, storedPrice], cancellationToken)).Should().Be(1);
        var readPrice = $"SELECT {columnName} AS \"Value\" FROM cms.{tableName} WHERE post_id = {{0}}";
        (await db.Database.SqlQueryRaw<int>(readPrice, product.Id).SingleAsync(cancellationToken)).Should().Be(storedPrice);

        await client.Request(_apiUrl).PutJsonAsync(request with { MetaFields = [],
            ExpectedVersion = (await client.Request(_apiUrl, postType.Id).GetJsonAsync<PostTypeDetailResponse>()).Version }).CatchUserActionError();
        var columnRemoved = await db.Database.SqlQuery<bool>($"""
            SELECT NOT EXISTS (SELECT 1 FROM cms.post_type_field_storage WHERE field_id = {price.Id})
                AND NOT EXISTS (
                    SELECT 1 FROM information_schema.columns
                    WHERE table_schema = 'cms' AND table_name = {tableName} AND column_name = {columnName}
                )
                AND (SELECT applied_version FROM cms.post_type_storage WHERE post_type_id = {postType.Id}) = 4
                AS "Value"
            """).SingleAsync(cancellationToken);
        columnRemoved.Should().BeTrue();

        async Task AssertStorageAsync(string dataType, long version)
        {
            var storageMatches = await db.Database.SqlQuery<bool>($"""
                SELECT EXISTS (
                    SELECT 1
                    FROM cms.post_type_field_storage AS field
                    JOIN cms.post_type_storage AS storage USING (post_type_id)
                    JOIN information_schema.columns AS col
                        ON col.table_schema = 'cms' AND col.table_name = storage.table_name
                        AND col.column_name = field.column_name
                    WHERE field.field_id = {price.Id} AND field.post_type_id = {postType.Id}
                        AND field.column_name = {columnName} AND storage.applied_version = {version}
                        AND col.data_type = {dataType} AND col.is_nullable = 'YES'
                ) AS "Value"
                """).SingleAsync(cancellationToken);
            storageMatches.Should().BeTrue();
        }
    }

    [IntegrationFact]
    public async Task UpdatePostType_WidenPopulatedScalar_PreservesValueAndRejectsNarrowing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var db = AppFixture.MarsDbContext();
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "wideproduct", Title = "Product" };
        var field = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "stock", Title = "Stock", IsNullable = true,
            Type = EMetaFieldType.Int,
        };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "stock-test", Title = "Product",
            UserId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken),
        };
        db.Posts.Add(post);
        db.MetaFields.Add(field);
        await db.SavePostsWithMetaAsync([new() { Post = post, MetaField = field, Type = field.Type, Int = int.MaxValue }],
            cancellationToken);
        var opened = (await client.Request("/api/Post/edit", post.Id)
            .GetJsonAsync<PostEditViewModel>(cancellationToken: cancellationToken)).Post;
        var openedStock = opened.MetaValues.Single();
        openedStock.Int.Should().Be(int.MaxValue);
        var stock = _fixture.Create<UpdateMetaFieldRequest>() with
        {
            Id = field.Id, Key = field.Key, Title = field.Title, Type = MetaFieldType.Long,
            IsNullable = true, IsMultiple = false, Disabled = false, ModelName = null, Options = null,
            Variants = null, Default = null, MinValue = null, MaxValue = null,
        };
        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = type.Id, ExpectedVersion = type.Version, TypeName = type.TypeName, MetaFields = [stock], PostStatusList = [], Disabled = false,
        };

        await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError();
        var values = PostScalarStorage.Query(db, type.Id, [field.Id], [post.Id]);
        (await values.SingleAsync(cancellationToken)).Long.Should().Be(int.MaxValue);
        var projected = await db.PostMetaValues.AsNoTracking().SingleAsync(value => value.PostId == post.Id, cancellationToken);
        projected.Int.Should().BeNull();
        projected.Long.Should().Be(int.MaxValue);

        var edited = await client.Request("/api/Post").PutJsonAsync(new UpdatePostRequest
        {
            Id = opened.Id, ExpectedVersion = opened.Version, Type = opened.Type, Title = opened.Title,
            Slug = opened.Slug, Status = opened.Status, Tags = opened.Tags, Content = opened.Content,
            Excerpt = opened.Excerpt, LangCode = opened.LangCode, CategoryIds = opened.CategoryIds,
            MetaValues = [_fixture.UpdateSimpleCreateMetaValueRequest(openedStock.Id, openedStock.MetaField!.Id, EMetaFieldType.Int)
                with { Int = 123 }],
        }, cancellationToken: cancellationToken).ReceiveJson<PostDetailResponse>();
        edited.Version.Should().BeGreaterThan(opened.Version);
        (await values.SingleAsync(cancellationToken)).Long.Should().Be(123L);

        var rejected = await client.Request(_apiUrl).AllowAnyHttpStatus()
            .PutJsonAsync(request with { MetaFields = [stock with { Type = MetaFieldType.Int }],
                ExpectedVersion = (await client.Request(_apiUrl, type.Id).GetJsonAsync<PostTypeDetailResponse>()).Version });
        rejected.StatusCode.Should().Be(StatusCodes.Status400BadRequest, await rejected.GetStringAsync());
        (await values.SingleAsync(cancellationToken)).Long.Should().Be(123L);
        (await db.MetaFields.AsNoTracking().SingleAsync(value => value.Id == field.Id, cancellationToken))
            .Type.Should().Be(EMetaFieldType.Long);
    }

    [IntegrationFact]
    public async Task UpdatePostType_AddOptionalFieldAfterListValuesExist_ReturnsCurrentEditModelAndForm()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var db = AppFixture.MarsDbContext();
        var type = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "editproduct", Title = "Product" };
        var sizes = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = type, Key = "sizes", Title = "Sizes",
            Type = EMetaFieldType.Int, IsNullable = true, IsMultiple = true,
        };
        var post = new PostEntity
        {
            Id = Guid.NewGuid(), PostType = type, Slug = "edit-product", Title = "Product",
            UserId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken),
        };
        db.Posts.Add(post);
        db.MetaFields.Add(sizes);
        await db.SavePostsWithMetaAsync([
            new() { Post = post, MetaField = sizes, Type = sizes.Type, Index = 0, Int = 10 },
            new() { Post = post, MetaField = sizes, Type = sizes.Type, Index = 1, Int = 20 },
        ], cancellationToken);

        var sizesRequest = _fixture.Create<UpdateMetaFieldRequest>() with
        {
            Id = sizes.Id, Key = sizes.Key, Title = sizes.Title, Type = MetaFieldType.Int,
            IsNullable = true, IsMultiple = true, Disabled = false, ModelName = null, Options = null,
            Variants = null, Default = null, MinValue = null, MaxValue = null,
        };
        var stock = sizesRequest with { Id = Guid.NewGuid(), Key = "stock", Title = "Stock", IsMultiple = false };
        var before = await client.Request("/api/Post", "edit", post.Id).GetJsonAsync<PostEditViewModel>();

        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = type.Id, TypeName = type.TypeName, MetaFields = [sizesRequest, stock], PostStatusList = [],
            Disabled = false, ExpectedVersion = before.PostType.Version,
        };
        await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError();

        var edit = await client.Request("/api/Post", "edit", post.Id).GetJsonAsync<PostEditViewModel>();
        edit.Post.MetaValues.Where(value => value.MetaField!.Id == sizes.Id).Select(value => value.Int)
            .Should().Equal(10, 20);
        edit.Post.MetaValues.Should().ContainSingle(value => value.MetaField!.Id == stock.Id);
        edit.Form.Field(sizes.Key).Should().NotBeNull();
        edit.Form.Field(stock.Key).Should().NotBeNull();

        var form = await client.Request(_apiUrl, "form", type.Id).GetJsonAsync<FormDefinition>();
        form.Field(stock.Key).Should().NotBeNull();
    }

    [IntegrationFact]
    public async Task UpdatePostType_RequiredScalarsWithDefaults_FillsLegacyPostsAndEnforcesNotNull()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var client = AppFixture.GetClient();
        var db = AppFixture.MarsDbContext();
        var postType = new PostTypeEntity { Id = Guid.NewGuid(), TypeName = "product", Title = "Product" };
        var userId = await db.Users.Select(user => user.Id).FirstAsync(cancellationToken);
        var priced = new PostEntity
        {
            Id = Guid.NewGuid(), Slug = "priced-product", Title = "Priced product", PostType = postType, UserId = userId,
        };
        var unpriced = new PostEntity
        {
            Id = Guid.NewGuid(), Slug = "unpriced-product", Title = "Unpriced product", PostType = postType, UserId = userId,
        };
        var existingPrice = new MetaFieldEntity
        {
            Id = Guid.NewGuid(), PostType = postType, Key = "price", Title = "Price",
            Type = EMetaFieldType.Decimal, IsNullable = true,
        };
        db.Posts.AddRange(priced, unpriced);
        db.MetaFields.Add(existingPrice);
        await db.SavePostsWithMetaAsync([
            new() { Post = priced, MetaField = existingPrice, Type = existingPrice.Type, Decimal = 22.75m },
        ], cancellationToken);

        var price = _fixture.Create<UpdateMetaFieldRequest>() with
        {
            Id = existingPrice.Id, Key = "price", Title = "Price", Type = MetaFieldType.Decimal,
            IsNullable = false, IsMultiple = false, Default = new() { Decimal = 12.5m },
            ModelName = null, Options = null, Variants = null, MinValue = null, MaxValue = null,
        };
        var stock = price with
        {
            Id = Guid.NewGuid(), Key = "stock", Title = "Stock", Type = MetaFieldType.Int, Default = new() { Int = 7 },
        };
        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = postType.Id, ExpectedVersion = postType.Version, TypeName = postType.TypeName, MetaFields = [price, stock], PostStatusList = [],
        };
        await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError();

        var constrained = await db.Database.SqlQuery<int>($"""
            SELECT count(*)::integer AS "Value"
            FROM cms.post_type_field_storage AS field
            JOIN cms.post_type_storage AS storage USING (post_type_id)
            JOIN information_schema.columns AS col
                ON col.table_schema = 'cms' AND col.table_name = storage.table_name AND col.column_name = field.column_name
            WHERE field.post_type_id = {postType.Id} AND field.is_required AND col.is_nullable = 'NO'
            """).SingleAsync(cancellationToken);
        constrained.Should().Be(2);
        await AssertMetaAsync(priced.Id, 22.75m, 7);
        await AssertMetaAsync(unpriced.Id, 12.5m, 7);

        var created = await client.Request("/api/PostJson").PostJsonAsync(new CreatePostJsonRequest
        {
            Type = postType.TypeName, Title = "New product",
            Meta = new Dictionary<string, JsonNode> { ["price"] = JsonValue.Create(30.25m)!, ["stock"] = JsonValue.Create(5)! },
        }).CatchUserActionError().ReceiveJson<PostJsonResponse>();
        await AssertMetaAsync(created.Id, 30.25m, 5);

        var error = await Assert.ThrowsAsync<PostgresException>(async () =>
            await db.Database.ExecuteSqlAsync($"""
                SELECT cms.write_post_scalar_columns({created.Id},
                    jsonb_build_array(jsonb_build_object('meta_field_id', {stock.Id})), false)
                """, cancellationToken));
        error.ConstraintName.Should().Be("cms_required_scalar_value");
        await AssertMetaAsync(created.Id, 30.25m, 5);

        // Diverge the typed value to check that the card, filter and grid read the same source.
        var setStock = $"UPDATE cms.post_type_{postType.Id:N} SET field_{stock.Id:N} = {{0}} WHERE post_id = {{1}}";
        await db.Database.ExecuteSqlRawAsync(setStock, [11, created.Id], cancellationToken);
        await AssertMetaAsync(created.Id, 30.25m, 11);
        var grid = await client.Request("/api/Post/by-type", postType.TypeName, "list/offset")
            .AppendQueryParam("MetaFields", stock.Key)
            .AppendQueryParam("Filters[0].Key", stock.Key)
            .AppendQueryParam("Filters[0].Op", PostGridFilterOps.Gte)
            .AppendQueryParam("Filters[0].Value", "10")
            .GetJsonAsync<ListDataResult<PostListItemResponse>>();
        var item = grid.Items.Should().ContainSingle().Subject;
        item.Id.Should().Be(created.Id);
        item.MetaColumns![stock.Key].Should().Be("11");

        async Task AssertMetaAsync(Guid id, decimal expectedPrice, int expectedStock)
        {
            var post = await client.Request("/api/PostJson", id).GetJsonAsync<PostJsonResponse>();
            ((JsonElement)post.Meta["price"]!).GetDecimal().Should().Be(expectedPrice);
            ((JsonElement)post.Meta["stock"]!).GetInt32().Should().Be(expectedStock);
        }
    }

    [IntegrationFact]
    public async Task UpdatePostType_ValidRequest_Succeeds()
    {
        //Arrange
        _ = nameof(PostTypeController.Update);
        _ = nameof(PostTypeRepository.Update);
        var client = AppFixture.GetClient();

        var postType = _fixture.Create<PostTypeEntity>();
        var ef = AppFixture.MarsDbContext();
        var metaFields = _fixture.CreateMany<MetaFieldEntity>(3).ToArray();
        postType.MetaFields = metaFields.ToList();
        ef.PostTypes.Add(postType);
        ef.SaveChanges();
        ef.ChangeTracker.Clear();
        var updatingId = postType.Id;

        var metafieldUpdateItem = _fixture.Create<UpdateMetaFieldRequest>() with
        {
            Id = metaFields[0].Id,
        };

        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = postType.Id,
            ExpectedVersion = postType.Version,
            MetaFields = [_fixture.Create<UpdateMetaFieldRequest>(), metafieldUpdateItem]
        };

        //Act
        var result = await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError().ReceiveJson<PostTypeSummaryResponse>();

        //Assert
        ef.ChangeTracker.Clear();
        result.Should().NotBeNull();
        result.Title.Should().Be(request.Title);

        var postTypeEntity = ef.PostTypes.Include(s => s.MetaFields!)
                                                .ThenInclude(s => s.Variants)
                                            .Include(s => s.Statuses)
                                            .FirstOrDefault(s => s.Id == updatingId);
        postTypeEntity.Should().NotBeNull();
        postTypeEntity.Should().BeEquivalentTo(request, options => options
            .ComparingRecordsByValue()
            .ComparingByMembers<UpdatePostTypeRequest>()
            .Excluding(s => s.PostStatusList)
            .Excluding(s => s.MetaFields)
            .ExcludingMissingMembers());
        postTypeEntity.Statuses.Should().AllSatisfy(e =>
        {
            var req = request.PostStatusList.First(s => s.Id == e.Id);
            e.Should().BeEquivalentTo(req, options => options
                .ComparingRecordsByValue()
                .ComparingByMembers<UpdatePostStatusRequest>()
                .ExcludingMissingMembers());
        });
        postTypeEntity.MetaFields.Should().AllSatisfy(e =>
        {
            var req = request.MetaFields.First(s => s.Id == e.Id);
            e.Should().BeEquivalentTo(req, options => options
                .ComparingRecordsByValue()
                .ComparingByMembers<UpdateMetaFieldRequest>()
                .Excluding(s => s.Variants)
                .ExcludingMissingMembers());

            e.Variants.Should().AllSatisfy(v =>
            {
                var va = req.Variants!.First(s => s.Id == v.Id);
                v.Should().BeEquivalentTo(va, options => options
                    .ComparingRecordsByValue()
                    .ComparingByMembers<UpdateMetaFieldVariantRequest>()
                    .ExcludingMissingMembers());
            });
        });
    }

    [IntegrationFact]
    public async Task UpdatePostType_WithSystemFields_StoresThemInTypeOptions()
    {
        //Arrange
        _ = nameof(PostTypeController.Update);
        _ = nameof(PostTypeController.GetEditModel);
        var client = AppFixture.GetClient();

        var ef = AppFixture.MarsDbContext();
        var postType = _fixture.Create<PostTypeEntity>();
        postType.TypeName = $"sys{Guid.NewGuid():N}"[..12];
        postType.EnabledFeatures = [PostTypeConstants.Features.Excerpt];
        postType.Options = null;

        ef.PostTypes.Add(postType);
        ef.SaveChanges();
        ef.ChangeTracker.Clear();

        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = postType.Id,
            ExpectedVersion = postType.Version,
            TypeName = postType.TypeName,
            EnabledFeatures = [PostTypeConstants.Features.Excerpt],
            ImageFieldKey = null,
            MetaFields = [],
            PostStatusList = [],
            SystemFields =
            [
                new FormFieldSettings
                {
                    Key = SystemFieldsCatalog.Slug,
                    Rules = [new FormRuleDefinition { Type = FormRuleCatalog.Unique }],
                },
                new FormFieldSettings { Key = SystemFieldsCatalog.Excerpt, Editor = FormEditorCatalog.Multiline },
            ],
        };

        //Act
        var result = await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError();

        //Assert
        result.StatusCode.Should().Be(StatusCodes.Status200OK);

        ef.ChangeTracker.Clear();
        var entity = ef.PostTypes.First(s => s.Id == postType.Id);
        entity.Options.GetSystemFields()!.Select(s => s.Key).Should()
              .Equal(SystemFieldsCatalog.Slug, SystemFieldsCatalog.Excerpt);
        entity.Options.GetFormLayout().Should().BeNull("параметры полей не пишутся в раскладку формы");

        var viewModel = await client.Request(_apiUrl, "edit", postType.Id)
                                    .GetJsonAsync<PostTypeEditViewModel>();

        viewModel.PostType.SystemFields!.Single(s => s.Key == SystemFieldsCatalog.Slug)
                 .Rules.Single().Type.Should().Be(FormRuleCatalog.Unique);
        viewModel.PostType.SystemFields!.Single(s => s.Key == SystemFieldsCatalog.Excerpt)
                 .Editor.Should().Be(FormEditorCatalog.Multiline);
    }

    [IntegrationFact]
    public async Task UpdatePostType_WithoutSystemFields_KeepsStoredOnes()
    {
        //Arrange
        _ = nameof(PostTypeController.Update);
        var client = AppFixture.GetClient();

        var ef = AppFixture.MarsDbContext();
        var postType = _fixture.Create<PostTypeEntity>();
        postType.TypeName = $"keep{Guid.NewGuid():N}"[..12];
        postType.Options = ((JsonNode?)null).WithSystemFields(
        [
            new FormFieldSettings { Key = SystemFieldsCatalog.Slug, Rules = [new FormRuleDefinition { Type = FormRuleCatalog.Unique }] },
        ]);

        ef.PostTypes.Add(postType);
        ef.SaveChanges();
        ef.ChangeTracker.Clear();

        var request = _fixture.Create<UpdatePostTypeRequest>() with
        {
            Id = postType.Id,
            ExpectedVersion = postType.Version,
            TypeName = postType.TypeName,
            MetaFields = [],
            PostStatusList = [],
            SystemFields = null,
        };

        //Act
        var result = await client.Request(_apiUrl).PutJsonAsync(request).CatchUserActionError();

        //Assert
        result.StatusCode.Should().Be(StatusCodes.Status200OK);

        ef.ChangeTracker.Clear();
        ef.PostTypes.First(s => s.Id == postType.Id).Options.GetSystemFields()!
          .Single().Key.Should().Be(SystemFieldsCatalog.Slug, "null в запросе сохранённые параметры не трогает");
    }
}
