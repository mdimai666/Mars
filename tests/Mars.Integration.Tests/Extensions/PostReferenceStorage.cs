using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace Mars.Integration.Tests.Extensions;

internal sealed class PostReferenceStorage
{
    public Guid ValueId { get; init; }
    public Guid PostId { get; init; }
    public Guid FieldId { get; init; }
    public int Index { get; init; }
    public Guid TargetId { get; init; }

    public static IQueryable<PostReferenceStorage> Query(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
    {
        var values = db.Database.SqlQuery<PostReferenceStorage>($"""
            SELECT reference.value_id, reference.post_id, reference.field_id, reference."index", reference.target_id
            FROM (
                SELECT value_id, post_id, field_id, "index", target_post_id AS target_id FROM cms.post_reference_values
                UNION ALL
                SELECT value_id, post_id, field_id, "index", file_id FROM cms.post_media_values
                UNION ALL
                SELECT value_id, post_id, field_id, "index", coalesce(file_id, user_id, feedback_id, nav_menu_id)
                FROM cms.post_builtin_reference_values
            ) AS reference
            JOIN cms.posts AS post ON post.id = reference.post_id
            WHERE reference.target_id IS NOT NULL AND post.post_type_id = {typeId} AND reference.field_id = ANY({fieldIds})
            """);
        return postIds is null ? values : values.Where(value => postIds.Contains(value.PostId));
    }
}
