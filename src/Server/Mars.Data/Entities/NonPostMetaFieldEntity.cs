namespace Mars.Data.Entities;

public class NonPostMetaFieldEntity : MetaFieldEntity
{
    public Guid? UserTypeId { get; set; }
    public virtual UserTypeEntity? UserType { get; set; }
    public Guid? PostCategoryTypeId { get; set; }
    public virtual PostCategoryTypeEntity? PostCategoryType { get; set; }

    public virtual ICollection<UserMetaValueEntity>? UserMetaValues { get; set; }
    public virtual ICollection<PostCategoryMetaValueEntity>? PostCategoryMetaValues { get; set; }
}
