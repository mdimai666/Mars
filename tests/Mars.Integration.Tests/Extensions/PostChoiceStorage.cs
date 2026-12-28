using Mars.Data.Contexts;
using Microsoft.EntityFrameworkCore;

namespace Mars.Integration.Tests.Extensions;

internal sealed class PostChoiceStorage
{
    public Guid ValueId { get; init; }
    public Guid PostId { get; init; }
    public Guid FieldId { get; init; }
    public int Index { get; init; }
    public Guid? VariantId { get; init; }
    public Guid[] VariantsIds { get; init; } = [];

    public static IQueryable<PostChoiceStorage> Query(
        MarsDbContext db, Guid typeId, Guid[] fieldIds, Guid[]? postIds = null)
        => db.Database.SqlQuery<PostChoiceStorage>($"""
            SELECT choice.value_id, choice.post_id, choice.field_id, choice."index", choice.variant_id, choice.variants_ids
            FROM cms.post_choice_values AS choice
            JOIN cms.posts AS post ON post.id = choice.post_id
            JOIN cms.meta_fields AS field ON field.id = choice.field_id AND field.post_type_id = post.post_type_id
            WHERE post.post_type_id = {typeId} AND choice.field_id = ANY({fieldIds})
              AND ({postIds}::uuid[] IS NULL OR choice.post_id = ANY({postIds}::uuid[]))
            """);
}
