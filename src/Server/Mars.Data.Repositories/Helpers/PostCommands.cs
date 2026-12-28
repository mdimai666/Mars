using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Core.Exceptions;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostCommands
{
    internal static async Task<Guid> CreateAsync(NpgsqlDataSource source, CreatePostQuery query, CancellationToken cancellationToken)
    {
        var id = query.Id.GetValueOrDefault() == Guid.Empty ? Guid.CreateVersion7() : query.Id!.Value;
        var metaJson = CmsMetaJson.WriteValues(query.MetaValues.Select(CmsMetaJson.WriteValue.FromQuery));

        try
        {
            return await source.ScalarAsync<Guid>("""
                SELECT cms.create_post(
                    $1, $2, $3, $4, $5, $6,
                    $7, $8, $9, $10, $11, $12::jsonb
                )
                """, cancellationToken, id, query.Type, query.UserId, query.Title, query.Slug, query.Tags.ToArray(), query.Status, query.Content, query.Excerpt, query.LangCode, query.CategoryIds.ToArray(), metaJson);
        }
        catch (PostgresException error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task<long> UpdateAsync(NpgsqlDataSource source, UpdatePostQuery query, CancellationToken cancellationToken)
    {
        var metaJson = query.MetaValues is null ? null
            : CmsMetaJson.WriteValues(query.MetaValues.Select(CmsMetaJson.WriteValue.FromQuery));

        try
        {
            return await source.ScalarAsync<long>("""
                SELECT cms.update_post(
                    $1, $2::bigint, $3,
                    $4, $5, $6, $7, $8,
                    $9, $10, $11, $12::jsonb
                )
                """, cancellationToken, query.Id, query.ExpectedVersion, query.Type, query.Title, query.Slug, query.Tags.ToArray(), query.Status, query.Content, query.Excerpt, query.LangCode, query.CategoryIds.ToArray(), metaJson);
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
        NpgsqlDataSource source, IReadOnlyCollection<PostMetaValueUpsert> items, CancellationToken cancellationToken)
    {
        var values = new Dictionary<(Guid, Guid), CmsMetaJson.WriteValue>();
        foreach (var item in items)
            values[(item.PostId, item.MetaField.Id)] = CmsMetaJson.WriteValue.FromGenerated(item);
        var metaJson = CmsMetaJson.WriteValues(values.Values);

        try
        {
            await source.ScalarAsync<int>("""
                SELECT cms.upsert_generated_post_meta_values($1::jsonb)
                """, cancellationToken, metaJson);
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
        NpgsqlDataSource source, IReadOnlyDictionary<Guid, long> versions, CancellationToken cancellationToken)
    {
        var entries = versions.ToArray();
        var ids = entries.Select(entry => entry.Key).ToArray();
        var expectedVersions = entries.Select(entry => entry.Value).ToArray();
        try
        {
            return await source.ScalarAsync<int>("""
                SELECT cms.delete_posts($1, $2)
                """, cancellationToken, ids, expectedVersions);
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
        _ => PostStorageErrors.Map(error),
    };
}
