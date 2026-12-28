using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;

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
