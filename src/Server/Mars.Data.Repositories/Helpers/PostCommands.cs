using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostCommands
{
    private static readonly JsonSerializerOptions _metaJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    internal static async Task<Guid> CreateAsync(MarsDbContext db, CreatePostQuery query, CancellationToken cancellationToken)
    {
        var id = query.Id.GetValueOrDefault() == Guid.Empty ? Guid.CreateVersion7() : query.Id!.Value;
        var metaJson = SerializeMetaValues(query.MetaValues.Select(value => value.ToEntity<PostMetaValueEntity>()));

        try
        {
            return await db.Database.SqlQuery<Guid>($"""
                SELECT cms.create_post(
                    {id}, cms.lock_writable_post_type({query.Type}), {query.UserId}, {query.Title}, {query.Slug}, {query.Tags.ToArray()},
                    {query.Status}, {query.Content}, {query.Excerpt}, {query.LangCode}, {query.CategoryIds.ToArray()}, {metaJson}::jsonb
                ) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task UpdateAsync(MarsDbContext db, UpdatePostQuery query, CancellationToken cancellationToken)
    {
        var version = await ReadVersionAsync(db, query.Id, cancellationToken);
        var metaJson = query.MetaValues is null ? null
            : SerializeMetaValues(query.MetaValues.Select(value => value.ToEntity<PostMetaValueEntity>()));

        try
        {
            await db.Database.SqlQuery<Guid>($"""
                SELECT cms.update_post(
                    {query.Id}, {version}::xid, cms.lock_writable_post_type({query.Type}),
                    {query.Title}, {query.Slug}, {query.Tags.ToArray()}, {query.Status}, {query.Content},
                    {query.Excerpt}, {query.LangCode}, {query.CategoryIds.ToArray()}, {metaJson}::jsonb
                ) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_update_post_version")
        {
            throw new ExpiredVersionTokenException("VersionToken Expired", error);
        }
        catch (PostgresException error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task DeleteAsync(MarsDbContext db, Guid id, CancellationToken cancellationToken)
    {
        var version = await ReadVersionAsync(db, id, cancellationToken);
        await DeleteAsync(db, [id], version, cancellationToken);
    }

    internal static async Task UpsertGeneratedValuesAsync(
        MarsDbContext db, IReadOnlyCollection<PostMetaValueUpsert> items, CancellationToken cancellationToken)
    {
        var fieldIds = items.Select(item => item.MetaField.Id).Distinct().ToArray();
        var fields = await db.MetaFields.AsNoTracking().Where(field => fieldIds.Contains(field.Id))
            .ToDictionaryAsync(field => field.Id, cancellationToken);
        var values = new Dictionary<(Guid, Guid), PostMetaValueEntity>();
        foreach (var item in items)
        {
            if (!fields.TryGetValue(item.MetaField.Id, out var field)) throw new NotFoundException();
            var value = new PostMetaValueEntity { PostId = item.PostId, MetaFieldId = field.Id, Type = field.Type };
            value.Set(field, item.Value);
            values[(item.PostId, field.Id)] = value;
        }
        var metaJson = SerializeMetaValues(values.Values);

        try
        {
            await db.Database.SqlQuery<int>($"""
                SELECT cms.upsert_generated_post_meta_values({metaJson}::jsonb) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_generated_post_meta_owner")
        {
            throw new NotFoundException(error.MessageText);
        }
        catch (PostgresException error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task<int> DeleteAsync(
        MarsDbContext db, Guid[] ids, string? expectedVersion, CancellationToken cancellationToken)
    {
        try
        {
            return await db.Database.SqlQuery<int>($"""
                SELECT cms.delete_posts({ids}, {expectedVersion}::xid) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_delete_post_version")
        {
            throw new ExpiredVersionTokenException("VersionToken Expired", error);
        }
        catch (PostgresException error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    private static async Task<string> ReadVersionAsync(MarsDbContext db, Guid id, CancellationToken cancellationToken)
    {
        var version = await db.Posts.Where(post => post.Id == id).Select(post => (uint?)post.Version)
            .SingleOrDefaultAsync(cancellationToken) ?? throw new NotFoundException();
        return version.ToString(CultureInfo.InvariantCulture);
    }

    private static MarsValidationException? ValidationError(PostgresException error) => error.ConstraintName switch
    {
        "cms_create_post_type" or "cms_update_post_type" or "cms_writable_post_type" =>
            MarsValidationException.FromSingleError("Type", error.MessageText),
        "cms_update_post_fields" => MarsValidationException.FromSingleError("MetaValues", error.MessageText),
        _ => PostScalarStorage.ValidationError(error),
    };

    internal static string SerializeMetaValues(IEnumerable<MetaValueBase> metaValues)
    {
        var values = metaValues.Select(value => new
        {
            Id = value.Id == Guid.Empty ? Guid.CreateVersion7() : value.Id,
            PostId = (value as PostMetaValueEntity)?.PostId,
            value.MetaFieldId,
            value.Type,
            value.Index,
            value.Bool,
            value.Int,
            value.Long,
            value.Float,
            value.Decimal,
            DateTime = FormatTimestamp(value.DateTime),
            value.StringShort,
            value.StringText,
            value.VariantId,
            value.VariantsIds,
            value.ModelId,
        });
        return JsonSerializer.Serialize(values, _metaJson);
    }

    private static string? FormatTimestamp(DateTime? value) => value switch
    {
        null => null,
        { } date when date == DateTime.MinValue => "-infinity",
        { } date when date == DateTime.MaxValue => "infinity",
        { } date => date.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
    };
}
