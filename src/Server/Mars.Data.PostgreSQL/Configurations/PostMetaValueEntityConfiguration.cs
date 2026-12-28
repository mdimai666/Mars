using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Mars.Data.PostgreSQL.Configurations;

public class PostMetaValueEntityConfiguration : IEntityTypeConfiguration<PostMetaValueEntity>
{
    public void Configure(EntityTypeBuilder<PostMetaValueEntity> entity)
    {
        entity.ToSqlQuery("SELECT * FROM cms.read_post_meta_values(NULL, NULL, false)");

        entity.HasOne(x => x.Post)
            .WithMany(x => x.MetaValues)
            .HasForeignKey(x => x.PostId);

        entity.HasOne(x => x.MetaField)
            .WithMany(x => x.PostMetaValues)
            .HasForeignKey(x => x.MetaFieldId);
    }
}
