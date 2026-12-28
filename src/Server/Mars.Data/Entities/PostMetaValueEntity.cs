namespace Mars.Data.Entities;

/// <summary>
/// Мета-значение поста. В PostgreSQL эта модель отображается на представление над типизированным хранилищем.
/// </summary>
public class PostMetaValueEntity : MetaValueBase
{
    public Guid PostId { get; set; }
    public virtual PostEntity? Post { get; set; }
}
