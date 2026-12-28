using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

public sealed class PostReferenceStorage
{
    public Guid ValueId { get; init; }
    public Guid PostId { get; init; }
    public Guid FieldId { get; init; }
    public int Index { get; init; }
    public Guid TargetId { get; init; }

    public static bool IsMapped(MetaFieldType type, string? modelName)
        => type is MetaFieldType.File or MetaFieldType.Image
           || (type == MetaFieldType.Relation
               && (modelName is "Post" or "File" or "User" or "Feedback" or "NavMenu"
                   || modelName?.StartsWith("Post.", StringComparison.Ordinal) == true));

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

    internal static MarsValidationException? ValidationError(Exception error)
    {
        var postgres = error as PostgresException ?? (error as DbUpdateException)?.InnerException as PostgresException;
        return postgres?.ConstraintName switch
        {
            "cms_post_reference_model" or "cms_post_media_target" or "cms_post_builtin_reference_target" =>
                MarsValidationException.FromSingleError(postgres.ColumnName ?? "MetaValues", postgres.MessageText),
            "post_builtin_reference_values_file_id_fkey" or "post_builtin_reference_values_user_id_fkey"
                or "post_builtin_reference_values_feedback_id_fkey" or "post_builtin_reference_values_nav_menu_id_fkey" =>
                MarsValidationException.FromSingleError("MetaValues", postgres.MessageText),
            "fk_post_media_file" => MarsValidationException.FromSingleError("MetaValues", "Поле ссылается на отсутствующий файл."),
            "fk_post_reference_target" or "fk_post_reference_target_type" =>
                MarsValidationException.FromSingleError("Id", "На пост ссылаются другие записи. Сначала удалите или измените эти связи."),
            _ => null,
        };
    }
}
