using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Repositories.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Mars.Integration.Tests.Extensions;

internal static class PostFixtureExtensions
{
    internal static async Task SavePostsWithMetaAsync(this MarsDbContext db, IEnumerable<PostMetaValueEntity> values,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var rows = values.ToList();
        foreach (var value in rows)
        {
            value.PostId = value.Post?.Id ?? value.PostId;
            value.MetaFieldId = value.MetaField?.Id ?? value.MetaFieldId;
        }

        foreach (var post in rows.GroupBy(value => value.PostId))
        {
            var payload = CmsMetaJson.WriteValues(post.Select(value => new CmsMetaJson.WriteValue(value.PostId, value.Id,
                value.MetaFieldId, (MetaFieldType)value.Type, value.Index, value.Bool, value.Int, value.Long, value.Float,
                value.Decimal, value.DateTime, value.StringShort, value.StringText, value.VariantId, value.VariantsIds, value.ModelId)));
            await db.Database.ExecuteSqlAsync($"""
                SELECT cms.write_post_scalar_columns({post.Key}, {payload}::jsonb, false);
                SELECT cms.write_post_field_value(value, true)
                FROM jsonb_populate_recordset(NULL::cms.post_field_value, {payload}::jsonb) AS value
                WHERE NOT EXISTS (SELECT FROM cms.post_type_field_storage WHERE field_id = value.meta_field_id);
                """, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
