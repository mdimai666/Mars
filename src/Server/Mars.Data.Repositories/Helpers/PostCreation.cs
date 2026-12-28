using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostCreation
{
    private static readonly JsonSerializerOptions _metaJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    internal static async Task<Guid> CreateAsync(MarsDbContext db, CreatePostQuery query, CancellationToken cancellationToken)
    {
        var id = query.Id.GetValueOrDefault() == Guid.Empty ? Guid.CreateVersion7() : query.Id!.Value;
        var values = query.MetaValues.Select(value => value.ToEntity<PostMetaValueEntity>()).Select(value => new
        {
            Id = value.Id == Guid.Empty ? Guid.CreateVersion7() : value.Id,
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
        var metaJson = JsonSerializer.Serialize(values, _metaJson);

        try
        {
            return await db.Database.SqlQuery<Guid>($"""
                SELECT cms.create_post(
                    {id}, {query.Type}, {query.UserId}, {query.Title}, {query.Slug}, {query.Tags.ToArray()},
                    {query.Status}, {query.Content}, {query.Excerpt}, {query.LangCode}, {query.CategoryIds.ToArray()}, {metaJson}::jsonb
                ) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_create_post_type")
        {
            throw MarsValidationException.FromSingleError(nameof(query.Type), error.MessageText);
        }
        catch (PostgresException error) when (PostScalarStorage.ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    private static string? FormatTimestamp(DateTime? value) => value switch
    {
        null => null,
        { } date when date == DateTime.MinValue => "-infinity",
        { } date when date == DateTime.MaxValue => "infinity",
        { } date => date.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
    };
}
