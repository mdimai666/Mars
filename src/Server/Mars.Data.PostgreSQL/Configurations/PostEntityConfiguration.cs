using Mars.Data.Constants;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using static Mars.Data.Constants.PostConstants;

namespace Mars.Data.PostgreSQL.Configurations;

public class PostEntityConfiguration : IEntityTypeConfiguration<PostEntity>
{
    public void Configure(EntityTypeBuilder<PostEntity> entity)
    {
        entity.ToTable("posts", "cms");

        entity.Property(e => e.CreatedAt)
           .HasDefaultValueSql("now()");

        entity.Property(x => x.Title).HasColumnType($"text").HasMaxLength(TitleMaxLength);
        entity.Property(x => x.Slug).HasColumnType($"varchar({SlugMaxLength})");
        // Выражение-индексы по lower(slug) (ix_posts_post_type_id_slug_lower, ix_posts_slug_lower)
        // созданы raw-SQL'ом в миграции 20260815151932_AddPostSlugIndexes — HasIndex выражения не умеет.
        entity.Property(x => x.Tags).HasColumnType($"character varying({EntityDefaultConstants.TagMaxLength})[]");
        entity.Property(x => x.Content).HasColumnType("text");
        entity.Property(x => x.Excerpt).HasColumnType("text").HasMaxLength(ExcerptMaxLength);

        //entity.Property(x => x.Type).HasColumnType($"varchar({PostTypeConstants.TypeNameMaxLength})");
        entity.Property(x => x.LangCode).HasColumnType($"varchar({LangCodeMaxLength})");

        // Relations

        entity.HasOne(x => x.PostStatus)
              .WithMany()
              .HasForeignKey(x => x.StatusId)
              .OnDelete(DeleteBehavior.SetNull);

        entity.HasMany(x => x.Files)
            .WithMany(x => x.Posts)
            .UsingEntity<PostFilesEntity>(
                l => l.HasOne(x => x.FileEntity).WithMany(x => x.PostFiles),
                r => r.HasOne(x => x.Post).WithMany(x => x.PostFiles),
                k => {
                    k.ToTable("post_files_entity", "cms");
                    k.HasKey(x => new { x.PostId, x.FileEntityId });
                }
            );

        //entity.HasOne(x => x.PostType)
        //      .WithMany(x => x.Posts)
        //      .IsRequired(false)
        //      .OnDelete(DeleteBehavior.Restrict)
        //      .HasForeignKey(post => post.Type)
        //      .HasPrincipalKey(postType => postType.TypeName)
        //      ;

    }
}
