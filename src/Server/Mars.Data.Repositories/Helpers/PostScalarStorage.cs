using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

public sealed class PostScalarStorage
{
    public Guid PostId { get; init; }
    public Guid FieldId { get; init; }
    public Guid? ValueId { get; init; }
    public int Index { get; init; }
    public bool HasValue { get; init; }
    public bool? Bool { get; init; }
    public int? Int { get; init; }
    public long? Long { get; init; }
    public double? Float { get; init; }
    public decimal? Decimal { get; init; }
    public DateTime? DateTime { get; init; }
    public string? StringShort { get; init; }
    public string? StringText { get; init; }

    public static bool IsMapped(MetaFieldEntity field)
        => field.PostTypeId is not null && PostTypeGridConstants.UsesScalarStorage(
            (MetaFieldType)field.Type, field.IsNullable, field.IsMultiple);

    public static bool CanMapRequired(MetaFieldType type, bool isNullable, bool isMultiple)
        => !isNullable && PostTypeGridConstants.UsesScalarStorage(type, true, isMultiple);

    public static bool IsListMapped(MetaFieldType type, bool isMultiple)
        => isMultiple && PostTypeGridConstants.UsesScalarStorage(type, true, false);

    public static async Task<HashSet<Guid>> RequiredFieldIdsAsync(
        MarsDbContext db, Guid[] fieldIds, CancellationToken cancellationToken)
    {
        if (fieldIds.Length == 0) return [];
        var ids = await db.Database.SqlQuery<Guid>($"""
            SELECT field_id AS "Value"
            FROM cms.post_type_field_storage
            WHERE is_required AND field_id = ANY({fieldIds})
            """).ToListAsync(cancellationToken);
        return ids.ToHashSet();
    }

    internal static async Task SaveChangesAsync(MarsDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception error) when (ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static MarsValidationException? ValidationError(Exception error)
    {
        if (PostReferenceStorage.ValidationError(error) is { } referenceError) return referenceError;
        var postgres = error as PostgresException ?? (error as DbUpdateException)?.InnerException as PostgresException;
        return postgres is { ConstraintName: "cms_required_scalar_value" or "cms_post_field_conversion" }
            ? MarsValidationException.FromSingleError(postgres.ColumnName ?? "MetaValues", postgres.MessageText)
            : null;
    }

    public static IQueryable<PostScalarStorage> Query(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
        => db.Database.SqlQuery<PostScalarStorage>($"""
            SELECT post_id, field_id, NULL::uuid AS value_id, 0 AS "index", true AS has_value,
                "bool", "int", "long", "float", "decimal", date_time, string_short, string_text
            FROM cms.read_post_scalar_values({typeId}, {fieldIds}, {postIds}::uuid[])
            """);

    public static IQueryable<PostScalarStorage> QueryList(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
        => db.Database.SqlQuery<PostScalarStorage>($"""
            SELECT value.post_id, value.field_id, value.value_id, value."index",
                num_nonnulls(value."bool", value."int", value."long", value."float", value."decimal",
                    value.date_time, value.string_short, value.string_text) > 0 AS has_value,
                value."bool", value."int", value."long", value."float", value."decimal",
                value.date_time, value.string_short, value.string_text
            FROM cms.post_scalar_list_values AS value
            JOIN cms.posts AS post ON post.id = value.post_id
            JOIN public.meta_fields AS field
                ON field.id = value.field_id AND field.post_type_id = post.post_type_id AND field.is_multiple
            WHERE post.post_type_id = {typeId} AND value.field_id = ANY({fieldIds})
              AND ({postIds}::uuid[] IS NULL OR value.post_id = ANY({postIds}::uuid[]))
            """);

    public static void Apply(PostMetaValueEntity target, PostScalarStorage? stored)
    {
        switch (target.MetaField.Type)
        {
            case EMetaFieldType.Bool: target.Bool = stored?.Bool; break;
            case EMetaFieldType.Int: target.Int = stored?.Int; break;
            case EMetaFieldType.Long: target.Long = stored?.Long; break;
            case EMetaFieldType.Float: target.Float = stored?.Float; break;
            case EMetaFieldType.Decimal: target.Decimal = stored?.Decimal; break;
            case EMetaFieldType.DateTime: target.DateTime = stored?.DateTime; break;
            case EMetaFieldType.String: target.StringShort = stored?.StringShort; break;
            case EMetaFieldType.Text: target.StringText = stored?.StringText; break;
        }
    }
}
