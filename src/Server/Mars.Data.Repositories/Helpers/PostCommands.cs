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
                    {id}, {query.Type}, {query.UserId}, {query.Title}, {query.Slug}, {query.Tags.ToArray()},
                    {query.Status}, {query.Content}, {query.Excerpt}, {query.LangCode}, {query.CategoryIds.ToArray()}, {metaJson}::jsonb
                ) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task<long> UpdateAsync(MarsDbContext db, UpdatePostQuery query, CancellationToken cancellationToken)
    {
        var metaJson = query.MetaValues is null ? null
            : SerializeMetaValues(query.MetaValues.Select(value => value.ToEntity<PostMetaValueEntity>()));

        try
        {
            return await db.Database.SqlQuery<long>($"""
                SELECT cms.update_post(
                    {query.Id}, {query.ExpectedVersion}::bigint, {query.Type},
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

    internal static async Task UpsertGeneratedValuesAsync(
        MarsDbContext db, IReadOnlyCollection<PostMetaValueUpsert> items, CancellationToken cancellationToken)
    {
        var values = new Dictionary<(Guid, Guid), PostMetaValueEntity>();
        foreach (var item in items)
        {
            var field = item.MetaField.ToEntity();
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
        MarsDbContext db, IReadOnlyDictionary<Guid, long> versions, CancellationToken cancellationToken)
    {
        var entries = versions.ToArray();
        var ids = entries.Select(entry => entry.Key).ToArray();
        var expectedVersions = entries.Select(entry => entry.Value).ToArray();
        try
        {
            return await db.Database.SqlQuery<int>($"""
                SELECT cms.delete_posts({ids}, {expectedVersions}) AS "Value"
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

    private static MarsValidationException? ValidationError(PostgresException error) => error.ConstraintName switch
    {
        "cms_writable_post_type" => MarsValidationException.FromSingleError("Type", error.MessageText),
        "cms_post_status" => MarsValidationException.FromSingleError("Status", error.MessageText),
        "cms_post_categories" or "fk_post_post_categories_entity_post_categories_post_category_id" =>
            MarsValidationException.FromSingleError("CategoryIds", error.MessageText),
        "cms_single_post_type" => MarsValidationException.FromSingleError("Type", error.MessageText),
        "cms_single_post_delete" => MarsValidationException.FromSingleError("Id", error.MessageText),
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
