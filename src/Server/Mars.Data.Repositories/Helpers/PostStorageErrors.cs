using Mars.Core.Exceptions;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostStorageErrors
{
    public static MarsValidationException? Map(PostgresException error) => error.ConstraintName switch
    {
        "cms_required_scalar_value" or "cms_post_field_conversion" or "cms_required_post_collection"
            or "cms_post_collection_cardinality" or "cms_post_choice_variant"
            or "cms_post_reference_model" or "cms_post_media_target" or "cms_post_builtin_reference_target"
            => MarsValidationException.FromSingleError(error.ColumnName ?? "MetaValues", error.MessageText),
        "post_builtin_reference_values_file_id_fkey" or "post_builtin_reference_values_user_id_fkey"
            or "post_builtin_reference_values_feedback_id_fkey" or "post_builtin_reference_values_nav_menu_id_fkey"
            => MarsValidationException.FromSingleError("MetaValues", error.MessageText),
        "fk_post_media_file"
            => MarsValidationException.FromSingleError("MetaValues", "Поле ссылается на отсутствующий файл."),
        "fk_post_reference_target" or "fk_post_reference_target_type"
            => MarsValidationException.FromSingleError("Id", "На пост ссылаются другие записи. Сначала удалите или измените эти ссылки."),
        _ => null,
    };
}
