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
        catch (Exception error)
        {
            var postgres = error as PostgresException ?? (error as DbUpdateException)?.InnerException as PostgresException;
            if (postgres is not { ConstraintName: "cms_required_scalar_value" }) throw;
            throw MarsValidationException.FromSingleError(postgres.ColumnName ?? "MetaValues", postgres.MessageText);
        }
    }

    public static IQueryable<PostScalarStorage> Query(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
        => db.Database.SqlQuery<PostScalarStorage>($"""
            SELECT post_id, field_id, "bool", "int", "long", "float", "decimal", date_time, string_short, string_text
            FROM cms.read_post_scalar_values({typeId}, {fieldIds}, {postIds}::uuid[])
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
