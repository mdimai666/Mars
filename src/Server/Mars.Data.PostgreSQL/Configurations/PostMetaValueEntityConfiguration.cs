using Mars.Data.Entities;
using Mars.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Mars.Data.PostgreSQL.Configurations;

public class PostMetaValueEntityConfiguration : IEntityTypeConfiguration<PostMetaValueEntity>
{
    public void Configure(EntityTypeBuilder<PostMetaValueEntity> entity)
    {
        // This writable view preserves the entity shape used by plugins and CLR selectors.
        entity.ToTable("post_meta_values", "cms", table => table.ExcludeFromMigrations());

        entity.Property(e => e.CreatedAt)
           .HasDefaultValueSql("now()")
           .IgnorePropertyFromUpdate();


        entity.HasOne(x => x.Post)
            .WithMany(x => x.MetaValues)
            .HasForeignKey(x => x.PostId);

        entity.HasOne(x => x.MetaField)
            .WithMany(x => x.PostMetaValues)
            .HasForeignKey(x => x.MetaFieldId);
    }
}
