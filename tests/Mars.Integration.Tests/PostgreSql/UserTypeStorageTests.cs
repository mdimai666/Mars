using System.Data;
using System.Text.Json.Nodes;
using FluentAssertions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Exceptions;
using Mars.Data.Constants;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.PostgreSQL;
using Mars.Data.Repositories;
using Mars.Identity.Abstractions.Dto.UserTypes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public sealed class UserTypeStorageTests(CmsSqlFixture fixture) : IClassFixture<CmsSqlFixture>
{
    [Fact]
    public async Task Read_SeveralUsersAndTypes_RoundTripsOnlySelectedValues()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var writer = CreateRuntimeContext();
        using var repository = new UserTypeRepository(writer);
        var boolean = Field("flag", MetaFieldType.Bool);
        var number = Field("number", MetaFieldType.Int);
        var large = Field("large", MetaFieldType.Long);
        var real = Field("real", MetaFieldType.Float);
        var money = Field("money", MetaFieldType.Decimal);
        var date = Field("date", MetaFieldType.DateTime);
        var text = Field("text", MetaFieldType.String);
        var select = Field("pick", MetaFieldType.Select);
        var choices = Field("picks", MetaFieldType.SelectMany) with { IsMultiple = true };
        var references = Field("related", MetaFieldType.Relation) with { ModelName = "User", IsMultiple = true };
        var file = Field("file", MetaFieldType.File);
        var image = Field("image", MetaFieldType.Image);
        var calculated = Field("calculated", MetaFieldType.Query);
        var type = await repository.Create(Definition(boolean, number, large, real, money, date, text,
            select, choices, references, file, image, calculated), ct);
        var body = Field("body", MetaFieldType.Text);
        var otherType = await repository.Create(Definition(body), ct);
        var first = User(type);
        var empty = User(type);
        var omitted = User(type);
        var second = User(otherType);
        var unselected = User(otherType);
        var attachment = new FileEntity()
        {
            Id = Guid.NewGuid(), UserId = fixture.AuthorId, FileName = "test.png", FileExt = "png",
            FilePhysicalPath = "test.png", FileVirtualPath = "/upload/test.png",
        };
        writer.Users.AddRange(first, empty, omitted, second, unselected);
        writer.Files.Add(attachment);
        await writer.SaveChangesAsync(ct);
        var blank = ModifyMetaValueDetailQuery.GetBlank(text) with { StringShort = "" };
        var actualDate = new DateTime(2025, 1, 2, 3, 4, 5);
        var firstChoice = Guid.NewGuid();
        var secondChoice = Guid.NewGuid();
        var selected = ModifyMetaValueDetailQuery.GetBlank(choices) with { VariantsIds = [secondChoice, firstChoice] };
        var emptyChoices = ModifyMetaValueDetailQuery.GetBlank(choices) with { Index = 5 };
        var relationLater = ModifyMetaValueDetailQuery.GetBlank(references) with
        {
            Id = Guid.Parse("10000000-0000-0000-0000-000000000002"), Index = 2, ModelId = fixture.AuthorId,
        };
        var relationEarlier = relationLater with
        {
            Id = Guid.Parse("10000000-0000-0000-0000-000000000001"), ModelId = fixture.EditorId,
        };
        var explicitNull = ModifyMetaValueDetailQuery.GetBlank(text) with { StringShort = null };

        await using (var transaction = await writer.Database.BeginTransactionAsync(ct))
        {
            var storage = new UserValueStorage(writer);
            await storage.ReplaceAsync(first.Id, type,
            [
                ModifyMetaValueDetailQuery.GetBlank(boolean) with { Bool = false },
                ModifyMetaValueDetailQuery.GetBlank(number) with { Int = 0 },
                ModifyMetaValueDetailQuery.GetBlank(large) with { Long = 1L << 40 },
                ModifyMetaValueDetailQuery.GetBlank(real) with { Float = 0.125 },
                ModifyMetaValueDetailQuery.GetBlank(money) with { Decimal = 10.23m },
                ModifyMetaValueDetailQuery.GetBlank(date) with { DateTime = actualDate },
                ModifyMetaValueDetailQuery.GetBlank(select) with { VariantId = firstChoice },
                ModifyMetaValueDetailQuery.GetBlank(file) with { ModelId = attachment.Id },
                ModifyMetaValueDetailQuery.GetBlank(image) with { ModelId = attachment.Id },
                ModifyMetaValueDetailQuery.GetBlank(calculated), blank, relationLater, relationEarlier, emptyChoices, selected,
            ], ct);
            await storage.ReplaceAsync(second.Id, otherType,
                [ModifyMetaValueDetailQuery.GetBlank(body) with { StringText = "another type" }], ct);
            await storage.ReplaceAsync(omitted.Id, type, [explicitNull], ct);
            await storage.ReplaceAsync(unselected.Id, otherType,
                [ModifyMetaValueDetailQuery.GetBlank(body) with { StringText = "not selected" }], ct);
            await transaction.CommitAsync(ct);
        }

        await using var reader = CreateRuntimeContext();
        var projection = await new UserValueStorage(reader).ReadAsync([first.Id, second.Id, empty.Id, omitted.Id, Guid.NewGuid()], ct);
        projection.Keys.Should().BeEquivalentTo([first.Id, second.Id, empty.Id, omitted.Id]);
        projection[empty.Id].Should().BeEmpty();
        projection[omitted.Id].Should().ContainSingle().Which.Should().Match<MetaValueDetailDto>(
            value => value.Id == explicitNull.Id && value.StringShort == null);
        projection[second.Id].Should().ContainSingle().Which.StringText.Should().Be("another type");
        var values = projection[first.Id].ToLookup(value => value.MetaField.Id);
        values[boolean.Id].Single().Bool.Should().BeFalse();
        values[number.Id].Single().Int.Should().Be(0);
        values[large.Id].Single().Long.Should().Be(1L << 40);
        values[real.Id].Single().Float.Should().Be(0.125);
        values[money.Id].Single().Decimal.Should().Be(10.23m);
        values[date.Id].Single().DateTime.Should().Be(actualDate);
        values[select.Id].Single().VariantId.Should().Be(firstChoice);
        values[text.Id].Single().StringShort.Should().BeEmpty();
        values[text.Id].Single().Id.Should().Be(blank.Id);
        values[choices.Id].Select(value => value.Id).Should().Equal(selected.Id, emptyChoices.Id);
        values[choices.Id].First().VariantsIds.Should().Equal(secondChoice, firstChoice);
        values[choices.Id].Last().VariantsIds.Should().BeEmpty();
        values[references.Id].Select(value => value.ModelId).Should().Equal(fixture.EditorId, fixture.AuthorId);
        values[file.Id].Single().ModelId.Should().Be(attachment.Id);
        values[image.Id].Single().ModelId.Should().Be(attachment.Id);
        values[calculated.Id].Should().BeEmpty();
    }

    [Fact]
    public async Task Replace_TypeChangeAndRollback_KeepsIdentityAndValuesConsistent()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var writer = CreateRuntimeContext();
        using var repository = new UserTypeRepository(writer);
        var number = Field("number", MetaFieldType.Int) with { IsNullable = false };
        var otherNumber = Field("other_number", MetaFieldType.Int);
        var text = Field("text", MetaFieldType.Text);
        var oldType = await repository.Create(Definition(number, otherNumber), ct);
        var newType = await repository.Create(Definition(text), ct);
        var user = User(oldType);
        var otherUser = User(oldType);
        writer.Users.AddRange(user, otherUser);
        await writer.SaveChangesAsync(ct);
        var item = ModifyMetaValueDetailQuery.GetBlank(number) with { Int = 42 };
        var next = ModifyMetaValueDetailQuery.GetBlank(text) with { StringText = "new type" };
        var storage = new UserValueStorage(writer);
        await using (var transaction = await writer.Database.BeginTransactionAsync(ct))
        {
            await storage.ReplaceAsync(user.Id, oldType, [item], ct);
            await transaction.CommitAsync(ct);
        }
        await using (var transaction = await writer.Database.BeginTransactionAsync(ct))
        {
            await Assert.ThrowsAsync<MarsValidationException>(() => storage.ReplaceAsync(user.Id, oldType, [next], ct));
            await Assert.ThrowsAsync<MarsValidationException>(() => storage.ReplaceAsync(user.Id, oldType, [item with { Int = null }], ct));
            var movedId = ModifyMetaValueDetailQuery.GetBlank(otherNumber, item.Id) with { Int = 1 };
            await Assert.ThrowsAsync<MarsValidationException>(() => storage.ReplaceAsync(user.Id, oldType, [movedId], ct));
            await Assert.ThrowsAsync<MarsValidationException>(() => storage.ReplaceAsync(otherUser.Id, oldType, [item], ct));
            await storage.RemoveForTypeChangeAsync(user.Id, oldType, ct);
            user.UserTypeId = newType;
            await writer.SaveChangesAsync(ct);
            await storage.ReplaceAsync(user.Id, newType, [next], ct);
            await transaction.RollbackAsync(ct);
        }
        writer.ChangeTracker.Clear();

        await using var reader = CreateRuntimeContext();
        var readStorage = new UserValueStorage(reader);
        (await readStorage.ReadAsync([user.Id], ct))[user.Id].Should().ContainSingle().Which.Int.Should().Be(42);
        (await reader.Users.Where(value => value.Id == user.Id).Select(value => value.UserTypeId).SingleAsync(ct)).Should().Be(oldType);
        await using (var transaction = await writer.Database.BeginTransactionAsync(ct))
        {
            await storage.RemoveForTypeChangeAsync(user.Id, oldType, ct);
            await writer.Users.Where(value => value.Id == user.Id)
                .ExecuteUpdateAsync(setter => setter.SetProperty(value => value.UserTypeId, newType), ct);
            await storage.ReplaceAsync(user.Id, newType, [next], ct);
            await transaction.CommitAsync(ct);
        }
        var changed = (await readStorage.ReadAsync([user.Id], ct))[user.Id].Should().ContainSingle().Which;
        changed.Id.Should().Be(next.Id);
        changed.StringText.Should().Be("new type");

        await writer.Users.Where(value => value.Id == user.Id).ExecuteDeleteAsync(ct);
        (await readStorage.ReadAsync([user.Id], ct)).Should().BeEmpty();
        await using var runtime = fixture.CreateApplicationConnection();
        await runtime.OpenAsync(ct);
        (await Sql(runtime, $"SELECT NOT EXISTS (SELECT FROM {UserTable(newType)} WHERE user_id = @id)", ("id", user.Id))
            .Scalar(ct)).Should().Be(true);
    }

    [Theory]
    [InlineData(false, IsolationLevel.ReadCommitted)]
    [InlineData(true, IsolationLevel.ReadCommitted)]
    [InlineData(false, IsolationLevel.RepeatableRead)]
    public async Task Replace_ConcurrentSameLongText_RejectsSecondOwner(bool multiple, IsolationLevel contenderIsolation)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var firstDb = CreateRuntimeContext();
        await using var secondDb = CreateRuntimeContext();
        using var repository = new UserTypeRepository(firstDb);
        var text = Field("body", MetaFieldType.Text) with
        {
            Options = JsonNode.Parse("""{"validators":[{"type":"unique"}]}"""),
            IsMultiple = multiple,
        };
        var type = await repository.Create(Definition(text), ct);
        var first = User(type);
        var second = User(type);
        firstDb.Users.AddRange(first, second);
        await firstDb.SaveChangesAsync(ct);
        var longText = string.Concat(Enumerable.Range(0, 400).Select(_ => Guid.NewGuid().ToString("N")));
        var firstValue = ModifyMetaValueDetailQuery.GetBlank(text) with { StringText = longText };
        var secondValue = ModifyMetaValueDetailQuery.GetBlank(text) with { StringText = longText };
        var firstStorage = new UserValueStorage(firstDb);
        var secondStorage = new UserValueStorage(secondDb);

        await using var firstTransaction = await firstDb.Database.BeginTransactionAsync(ct);
        await using var secondTransaction = await secondDb.Database.BeginTransactionAsync(contenderIsolation, ct);
        var contenderPid = ((NpgsqlConnection)secondDb.Database.GetDbConnection()).ProcessID;
        var firstValues = multiple
            ? new[] { firstValue, firstValue with { Id = Guid.NewGuid(), Index = 1 } }
            : [firstValue];
        await firstStorage.ReplaceAsync(first.Id, type, firstValues, ct);
        var contender = secondStorage.ReplaceAsync(second.Id, type, [secondValue], ct);
        await using var observer = fixture.CreateApplicationConnection();
        await observer.OpenAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!contender.IsCompleted && (bool)(await Sql(observer,
            "SELECT cardinality(pg_blocking_pids(@pid)) = 0", ("pid", contenderPid)).Scalar(timeout.Token))!)
        {
            await Task.Delay(20, timeout.Token);
        }
        contender.IsCompleted.Should().BeFalse("the competing writer must wait for the first transaction");
        await firstTransaction.CommitAsync(ct);
        if (contenderIsolation == IsolationLevel.RepeatableRead)
        {
            (await Assert.ThrowsAsync<PostgresException>(() => contender)).SqlState.Should().Be(PostgresErrorCodes.SerializationFailure);
        }
        else
        {
            await Assert.ThrowsAsync<MarsValidationException>(() => contender);
        }
        await secondTransaction.RollbackAsync(ct);

        (await secondStorage.IsOccupiedAsync(text, longText, null, ct)).Should().BeTrue();
        (await secondStorage.IsOccupiedAsync(text, longText, first.Id, ct)).Should().BeFalse();
        (await secondStorage.IsOccupiedAsync(text, longText + "different", null, ct)).Should().BeFalse();
        (await secondStorage.ReadAsync([second.Id], ct))[second.Id].Should().BeEmpty();
        await using (var transaction = await firstDb.Database.BeginTransactionAsync(ct))
        {
            await firstStorage.ReplaceAsync(first.Id, type, [firstValue with { StringText = "" }], ct);
            await firstStorage.ReplaceAsync(second.Id, type, [secondValue with { StringText = "" }], ct);
            await transaction.CommitAsync(ct);
        }
        (await secondStorage.IsOccupiedAsync(text, "", null, ct)).Should().BeFalse();
        (await Assert.ThrowsAsync<PostgresException>(() =>
            Sql(observer, "DELETE FROM user_data_private.uniqueness_locks").Execute(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
    }

    [Fact]
    public async Task Update_EnablesUniquenessOnPopulatedField_RejectsDuplicatesAndAllowsLaterRemoval()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateRuntimeContext();
        using var repository = new UserTypeRepository(db);
        var number = Field("number", MetaFieldType.Int);
        var definition = Definition(number);
        var typeId = await repository.Create(definition, ct);
        var first = User(typeId);
        var second = User(typeId);
        db.Users.AddRange(first, second);
        await db.SaveChangesAsync(ct);
        var unique = number with { Options = JsonNode.Parse("""{"validators":[{"type":"unique"}]}""") };
        var storage = new UserValueStorage(db);
        var firstValue = ModifyMetaValueDetailQuery.GetBlank(number) with { Int = 5 };
        var secondValue = ModifyMetaValueDetailQuery.GetBlank(number) with { Int = 5 };
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await storage.ReplaceAsync(first.Id, typeId, [firstValue], ct);
            await storage.ReplaceAsync(second.Id, typeId, [secondValue], ct);
            await transaction.CommitAsync(ct);
        }

        await Assert.ThrowsAsync<MarsValidationException>(() => repository.Update(Update(definition, typeId, unique), ct));
        db.ChangeTracker.Clear();
        (await repository.GetDetail(typeId, ct))!.MetaFields.Single().Options.Should().BeNull();
        (await storage.ReadAsync([first.Id, second.Id], ct)).Values.Select(values => values.Single().Int).Should().Equal(5, 5);

        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await storage.ReplaceAsync(second.Id, typeId, [secondValue with { Int = 9 }], ct);
            await transaction.CommitAsync(ct);
        }
        await repository.Update(Update(definition, typeId, unique), ct);
        var widened = unique with { Key = "renamed_number", Type = MetaFieldType.Long };
        await repository.Update(Update(definition, typeId, widened), ct);
        var persisted = (await storage.ReadAsync([second.Id], ct))[second.Id].Single();
        persisted.Id.Should().Be(secondValue.Id);
        persisted.Long.Should().Be(9L);
        (await storage.IsOccupiedAsync(widened, 9L, null, ct)).Should().BeTrue();
        await repository.Update(Update(definition, typeId), ct);
        (await storage.ReadAsync([first.Id, second.Id], ct)).Values.Should().OnlyContain(values => values.Count == 0);
        (await repository.GetDetail(typeId, ct))!.MetaFields.Should().BeEmpty();
    }

    [Fact]
    public async Task UserTypeLifecycle_RestrictedRuntime_CreatesAltersAndDropsStorage()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateRuntimeContext();
        using var repository = new UserTypeRepository(db);
        var number = Field("number", MetaFieldType.Int);
        var choice = Field("choice", MetaFieldType.SelectMany);
        var query = Field("calculated", MetaFieldType.Query);
        var relation = Field("owner", MetaFieldType.Relation) with { ModelName = "User" };
        var list = Field("items", MetaFieldType.Text) with { IsMultiple = true };
        var definition = Definition(number, choice, query, relation, list);
        var typeId = await repository.Create(definition, ct);
        var table = UserTable(typeId);
        var column = FieldName(number.Id);
        var choiceTable = $"user_data.{FieldName(choice.Id)}";
        var relationTable = $"user_data.{FieldName(relation.Id)}";
        var listTable = $"user_data.{FieldName(list.Id)}";
        var user = User(typeId);
        var emptyUser = User(typeId);
        var nullUser = User(typeId);
        db.Users.AddRange(user, emptyUser, nullUser);
        await db.SaveChangesAsync(ct);

        var valueId = Guid.NewGuid();
        var choiceId = Guid.NewGuid();
        var firstVariant = Guid.NewGuid();
        var secondVariant = Guid.NewGuid();
        await using var runtime = fixture.CreateApplicationConnection();
        await runtime.OpenAsync(ct);
        await Sql(runtime, $"""
            INSERT INTO {table} (user_id, {column}, {column}_id, {column}_index)
                VALUES (@owner, 0, @value, 0), (@nullOwner, NULL, gen_random_uuid(), 0), (@emptyOwner, NULL, NULL, NULL);
            INSERT INTO {choiceTable} (id, user_id, position) VALUES (@choice, @owner, 0);
            INSERT INTO {choiceTable}_choices (value_id, position, variant_id)
                VALUES (@choice, 1, @second), (@choice, 0, @first);
            INSERT INTO {relationTable} (id, user_id, position, value)
                VALUES (gen_random_uuid(), @owner, 0, @related);
            INSERT INTO {listTable} (id, user_id, position, value)
                VALUES (gen_random_uuid(), @owner, 3, 'last'), (gen_random_uuid(), @owner, 0, '');
            """, ("owner", user.Id), ("value", valueId), ("choice", choiceId),
            ("first", firstVariant), ("second", secondVariant), ("nullOwner", nullUser.Id), ("emptyOwner", emptyUser.Id),
            ("related", fixture.AuthorId))
            .Execute(ct);

        (await Sql(runtime, $"""
            SELECT (SELECT array_agg(variant_id ORDER BY position) FROM {choiceTable}_choices)
                = ARRAY[@first, @second] AND to_regclass(@queryTable) IS NULL
                AND (SELECT array_agg(value ORDER BY position, id) FROM {listTable}) = ARRAY['', 'last']
                AND NOT EXISTS (SELECT FROM information_schema.columns
                  WHERE table_schema = 'user_data' AND table_name = @tableName AND column_name = @queryName)
                AND pg_typeof((SELECT {column} FROM {table} LIMIT 1))::text = 'integer'
                AND pg_typeof((SELECT {column}_id FROM {table} LIMIT 1))::text = 'uuid'
                AND pg_typeof((SELECT {column}_index FROM {table} LIMIT 1))::text = 'integer'
                AND pg_typeof((SELECT value FROM {relationTable} LIMIT 1))::text = 'uuid'
                AND pg_typeof((SELECT value FROM {listTable} LIMIT 1))::text = 'text'
                AND EXISTS (SELECT FROM {table} WHERE user_id = @nullOwner AND {column} IS NULL AND {column}_id IS NOT NULL)
                AND EXISTS (SELECT FROM {table} WHERE user_id = @emptyOwner AND {column}_id IS NULL)
                AND NOT has_schema_privilege(current_user, 'user_data', 'CREATE')
                AND NOT has_function_privilege(current_user, 'core.sync_user_field_storage()', 'EXECUTE')
            """, ("first", firstVariant), ("second", secondVariant), ("queryTable", $"user_data.{FieldName(query.Id)}"),
            ("queryName", FieldName(query.Id)), ("tableName", table.Split('.')[1]), ("nullOwner", nullUser.Id),
            ("emptyOwner", emptyUser.Id)).Scalar(ct)).Should().Be(true);
        (await Assert.ThrowsAsync<PostgresException>(() =>
            Sql(runtime, "CREATE TABLE user_data.forbidden (id uuid)").Execute(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege);
        (await Assert.ThrowsAsync<PostgresException>(() =>
            Sql(runtime, $"INSERT INTO {table} (user_id) VALUES (@id)", ("id", fixture.AuthorId)).Execute(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);
        (await Assert.ThrowsAsync<PostgresException>(() =>
            Sql(runtime, $"UPDATE {relationTable} SET value = gen_random_uuid()").Execute(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

        var renamed = number with { Key = "renamed", Title = "Renamed", Type = MetaFieldType.Long };
        var newField = Field("new_bool", MetaFieldType.Bool);
        await repository.Update(Update(definition, typeId, renamed, query, newField, relation, list), ct);
        (await Sql(runtime, $"""
            SELECT pg_typeof({column})::text = 'bigint' AND {column} = 0 AND {column}_id = @id
                AND to_regclass(@choices) IS NULL AND to_regclass(@choiceItems) IS NULL
                AND pg_typeof({FieldName(newField.Id)})::text = 'boolean'
                AND {FieldName(newField.Id)} IS NULL FROM {table} WHERE user_id = @owner
            """, ("owner", user.Id), ("id", valueId), ("choices", choiceTable), ("choiceItems", $"{choiceTable}_choices"))
            .Scalar(ct)).Should().Be(true);

        var otherType = await repository.Create(Definition(Field("files", MetaFieldType.File)), ct);
        (await Assert.ThrowsAsync<PostgresException>(() =>
            Sql(runtime, "UPDATE core.users SET user_type_id = @type WHERE id = @id", ("type", otherType), ("id", user.Id)).Execute(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.ForeignKeyViolation);

        (await repository.DeleteMany(new() { Ids = [typeId, otherType, Guid.NewGuid()] }, ct)).Should().Be(2);
        (await Sql(runtime, "SELECT to_regclass(@left) IS NULL AND to_regclass(@right) IS NULL",
            ("left", table), ("right", UserTable(otherType))).Scalar(ct)).Should().Be(true);
    }

    [Fact]
    public async Task Update_ConversionWithStoredData_WritesOnlyLosslessChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateRuntimeContext();
        using var repository = new UserTypeRepository(db);
        var number = Field("number", MetaFieldType.Int);
        var definition = Definition(number);
        var typeId = await repository.Create(definition, ct);
        var user = User(typeId);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);
        var table = UserTable(typeId);
        var column = FieldName(number.Id);
        await using var runtime = fixture.CreateApplicationConnection();
        await runtime.OpenAsync(ct);
        await Sql(runtime, $"""
            INSERT INTO {table} (user_id, {column}, {column}_id, {column}_index) VALUES (@user, 42, gen_random_uuid(), 0);
            """, ("user", user.Id)).Execute(ct);

        await Assert.ThrowsAsync<MarsValidationException>(() =>
            repository.Update(Update(definition, typeId, number with { Type = MetaFieldType.Bool }), ct));
        db.ChangeTracker.Clear();
        (await Sql(runtime, $"SELECT {column} FROM {table} WHERE user_id = @user", ("user", user.Id)).Scalar(ct))
            .Should().Be(42);

        var widened = number with { Type = MetaFieldType.Long };
        await repository.Update(Update(definition, typeId, widened), ct);
        await Assert.ThrowsAsync<MarsValidationException>(() =>
            repository.Update(Update(definition, typeId, widened with { Type = MetaFieldType.Bool }), ct));
        db.ChangeTracker.Clear();
        (await repository.GetDetail(typeId, ct))!.MetaFields.Single().Type.Should().Be(MetaFieldType.Long);
        (await Sql(runtime, $"SELECT {column} FROM {table} WHERE user_id = @user", ("user", user.Id)).Scalar(ct))
            .Should().Be(42L);
        await repository.Delete(typeId, ct);
        (await Sql(runtime, "SELECT to_regclass(@table) IS NULL", ("table", table)).Scalar(ct)).Should().Be(true);
    }

    [Fact]
    public async Task AlterField_ConcurrentUncommittedWrite_ValidatesCommittedValuesBeforeChangingSchema()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = CreateRuntimeContext();
        using var repository = new UserTypeRepository(db);
        var field = Field("number", MetaFieldType.Int);
        var typeId = await repository.Create(Definition(field), ct);
        var user = User(typeId);
        db.Users.Add(user);
        await db.SaveChangesAsync(ct);

        await using var writer = fixture.CreateApplicationConnection();
        await using var editor = fixture.CreateApplicationConnection();
        await writer.OpenAsync(ct);
        await editor.OpenAsync(ct);
        var table = UserTable(typeId);
        var column = FieldName(field.Id);
        await using var transaction = await writer.BeginTransactionAsync(ct);
        await Sql(writer, $"""
            INSERT INTO {table} (user_id, {column}, {column}_id, {column}_index) VALUES (@id, 3, gen_random_uuid(), 0)
            """, ("id", user.Id)).Execute(ct);
        var changeSql = "UPDATE public.meta_fields SET type = 3 WHERE id = @id";
        await Sql(editor, "SET lock_timeout = '100ms'").Execute(ct);
        (await Assert.ThrowsAsync<PostgresException>(() => Sql(editor, changeSql, ("id", field.Id)).Execute(ct)))
            .SqlState.Should().Be(PostgresErrorCodes.LockNotAvailable);
        await transaction.CommitAsync(ct);
        await Sql(editor, "RESET lock_timeout").Execute(ct);
        (await Assert.ThrowsAsync<PostgresException>(() => Sql(editor, changeSql, ("id", field.Id)).Execute(ct)))
            .ConstraintName.Should().Be("user_field_storage");
        (await Sql(editor, $"SELECT {column} FROM {table} WHERE user_id = @id", ("id", user.Id)).Scalar(ct)).Should().Be(3);
    }

    [Fact]
    public async Task UserTypeLifecycle_SharedCatalog_PreservesCategoryFieldsAndSequenceRls()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var owner = fixture.CreateCatalogConnection();
        await owner.OpenAsync(ct);
        var categoryId = Guid.NewGuid();
        var categoryFieldId = Guid.NewGuid();
        await Sql(owner, """
            INSERT INTO cms.post_category_types (id, title, type_name, tags) VALUES (@category, 'Category', 'stage2_category', '{}');
            INSERT INTO public.meta_fields (id, post_category_type_id, key, title, description, hidden, disabled,
                is_nullable, is_multiple, "order", tags, type)
            VALUES (@field, @category, 'shared', 'Shared', '', false, false, true, false, 0, '{}', 9);
            INSERT INTO public.meta_sequences (id, meta_field_id, scope_key, last_value)
            VALUES (gen_random_uuid(), @field, 'default', 77);
            """, ("category", categoryId), ("field", categoryFieldId)).Execute(ct);

        await using var db = CreateRuntimeContext();
        using var repository = new UserTypeRepository(db);
        var userField = Field("shared", MetaFieldType.Int);
        var definition = Definition(userField);
        var typeId = await repository.Create(definition, ct);

        await using var runtime = fixture.CreateApplicationConnection();
        await runtime.OpenAsync(ct);
        await Sql(runtime, """
            INSERT INTO public.meta_sequences (id, meta_field_id, scope_key, last_value)
            VALUES (gen_random_uuid(), @field, 'default', 1)
            """, ("field", userField.Id)).Execute(ct);
        (await Sql(runtime, """
            SELECT NOT EXISTS (SELECT FROM public.meta_fields WHERE id = @categoryField)
                AND NOT EXISTS (SELECT FROM public.meta_sequences WHERE meta_field_id = @categoryField)
                AND EXISTS (SELECT FROM public.meta_sequences WHERE meta_field_id = @userField)
            """, ("categoryField", categoryFieldId), ("userField", userField.Id)).Scalar(ct)).Should().Be(true);

        await repository.Update(Update(definition, typeId, userField with { Type = MetaFieldType.Long }), ct);
        await repository.Delete(typeId, ct);
        (await Sql(owner, """
            SELECT (SELECT type FROM public.meta_fields WHERE id = @categoryField) = 9
                AND (SELECT last_value FROM public.meta_sequences WHERE meta_field_id = @categoryField) = 77
                AND NOT EXISTS (SELECT FROM public.meta_sequences WHERE meta_field_id = @userField)
            """, ("categoryField", categoryFieldId), ("userField", userField.Id)).Scalar(ct)).Should().Be(true);
    }

    private MarsDbContext CreateRuntimeContext()
    {
        using var runtime = fixture.CreateApplicationConnection();
        return new MarsDbContextPostgreSQLFactory(new()
        {
            ConnectionString = runtime.ConnectionString,
            ProviderName = DatabaseProviderConstants.PostgreSQL
        }).CreateInstance();
    }

    private static UserEntity User(Guid typeId) =>
        new() { Id = Guid.NewGuid(), UserTypeId = typeId, FirstName = "Test", LastName = "User" };

    private static CreateUserTypeQuery Definition(params MetaFieldDto[] fields) =>
        new() { Title = "Test type", TypeName = $"type_{Guid.NewGuid():N}", Tags = [], MetaFields = fields };

    private static UpdateUserTypeQuery Update(CreateUserTypeQuery definition, Guid id, params MetaFieldDto[] fields) =>
        new() { Id = id, Title = "Renamed type", TypeName = definition.TypeName + "_renamed", Tags = [], MetaFields = fields };

    private static MetaFieldDto Field(string key, MetaFieldType type) => new()
    {
        Id = Guid.NewGuid(), Title = key, Key = key, Type = type, MaxValue = null, MinValue = null,
        Description = "", IsNullable = true, IsMultiple = false, Default = null, Options = null, Order = 0,
        Tags = [], Hidden = false, Disabled = false, Variants = [], ModelName = null,
    };

    private static string UserTable(Guid id) => $"user_data.user_{id:N}";
    private static string FieldName(Guid id) => $"field_{id:N}";

    private static SqlStatement Sql(NpgsqlConnection connection, string sql, params (string Key, object Value)[] parameters) =>
        new(connection, sql, parameters);

    private sealed record SqlStatement(NpgsqlConnection Connection, string Sql, (string Key, object Value)[] Parameters)
    {
        public async Task Execute(CancellationToken ct)
        {
            await using var command = Command();
            await command.ExecuteNonQueryAsync(ct);
        }

        public async Task<object?> Scalar(CancellationToken ct)
        {
            await using var command = Command();
            return await command.ExecuteScalarAsync(ct);
        }

        private NpgsqlCommand Command()
        {
            var command = new NpgsqlCommand(Sql, Connection);
            foreach (var (key, value) in Parameters)
                command.Parameters.AddWithValue(key, value);
            return command;
        }
    }
}
