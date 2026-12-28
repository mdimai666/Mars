namespace Mars.Data.Entities;

/// <summary>
/// Мета-значение категории постов (таблица <c>post_category_meta_values</c>).
/// </summary>
public class PostCategoryMetaValueEntity : MetaValueBase
{
    public virtual NonPostMetaFieldEntity? MetaField { get; set; }
    public override MetaFieldEntity? FieldDefinition => MetaField;

    public Guid PostCategoryId { get; set; }
    public virtual PostCategoryEntity? PostCategory { get; set; }
}
