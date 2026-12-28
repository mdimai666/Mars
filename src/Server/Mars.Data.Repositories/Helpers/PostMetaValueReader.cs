using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories.Helpers;

public static class PostMetaValueReader
{
    public static IQueryable<PostMetaValueEntity> Query(
        MarsDbContext db, Guid[] postIds, Guid[]? fieldIds = null, bool retainUnresolvedReferences = false)
        => db.ReadCmsPostMetaValues(postIds, fieldIds, retainUnresolvedReferences).AsNoTracking();

    public static IQueryable<PostMetaValueEntity> QueryField(MarsDbContext db, Guid fieldId)
        => db.PostMetaValues.FromSql($"""
            SELECT value.*
            FROM cms.read_post_meta_values(
                ARRAY(
                    SELECT post.id
                    FROM cms.posts AS post
                    JOIN public.meta_fields AS field ON field.post_type_id = post.post_type_id
                    WHERE field.id = {fieldId}
                ),
                ARRAY[{fieldId}]::uuid[],
                true
            ) AS value
            """).AsNoTracking();
}
