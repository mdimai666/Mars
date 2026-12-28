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
    public Guid TargetPostId { get; init; }

    public static bool IsMapped(MetaFieldType type, string? modelName)
        => type == MetaFieldType.Relation
           && (modelName == "Post" || modelName?.StartsWith("Post.", StringComparison.Ordinal) == true);

    public static IQueryable<PostReferenceStorage> Query(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
    {
        var values = db.Database.SqlQuery<PostReferenceStorage>($"""
            SELECT reference.value_id, reference.post_id, reference.field_id, reference."index", reference.target_post_id
            FROM cms.post_reference_values AS reference
            JOIN cms.posts AS post ON post.id = reference.post_id
            WHERE post.post_type_id = {typeId} AND reference.field_id = ANY({fieldIds})
            """);
        return postIds is null ? values : values.Where(value => postIds.Contains(value.PostId));
    }

    internal static MarsValidationException? ValidationError(Exception error)
    {
        var postgres = error as PostgresException ?? (error as DbUpdateException)?.InnerException as PostgresException;
        return postgres?.ConstraintName switch
        {
            "cms_post_reference_model" => MarsValidationException.FromSingleError(postgres.ColumnName ?? "MetaValues", postgres.MessageText),
            "fk_post_reference_target" or "fk_post_reference_target_type" =>
                MarsValidationException.FromSingleError("Id", "На пост ссылаются другие записи. Сначала удалите или измените эти связи."),
            _ => null,
        };
    }
}
