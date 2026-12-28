using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories.Helpers;

public sealed record PostDecimalStorage(Guid PostId, Guid FieldId, decimal? Value)
{
    public static bool IsMapped(MetaFieldEntity field)
        => field is { Type: EMetaFieldType.Decimal, IsNullable: true, IsMultiple: false, PostTypeId: not null };

    public static IQueryable<PostDecimalStorage> Query(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
        => db.Database.SqlQuery<PostDecimalStorage>($"""
            SELECT post_id, field_id, decimal_value AS value
            FROM cms.read_post_decimal_values({typeId}, {fieldIds}, {postIds}::uuid[])
            """);
}
