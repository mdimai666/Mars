namespace Mars.Data.Entities;

/// <summary>
/// Мета-значение поста. В PostgreSQL эта модель отображается на представление над типизированным хранилищем.
/// </summary>
public class PostMetaValueEntity : MetaValueBase
{
    public virtual MetaFieldEntity? MetaField { get; set; }
    public override MetaFieldEntity? FieldDefinition => MetaField;

    public Guid PostId { get; set; }
    public virtual PostEntity? Post { get; set; }
}
