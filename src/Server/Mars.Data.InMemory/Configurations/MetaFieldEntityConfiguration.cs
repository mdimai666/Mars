using Mars.Data.Constants;
using Mars.Data.Entities;
using Mars.Data.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using static Mars.Data.Constants.PostTypeConstants;

namespace Mars.Data.InMemory.Configurations;

public class MetaFieldEntityConfiguration : IEntityTypeConfiguration<MetaFieldEntity>
{
    public void Configure(EntityTypeBuilder<MetaFieldEntity> entity)
    {
        entity.ToTable("meta_fields", "cms");
        ConfigureProperties(entity);

        entity.HasOne(x => x.PostType)
            .WithMany(x => x.MetaFields)
            .HasForeignKey(x => x.PostTypeId)
            .OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(x => new { x.PostTypeId, x.Key }).IsUnique();

    }

    internal static void ConfigureProperties<TField>(EntityTypeBuilder<TField> entity) where TField : MetaFieldEntity
    {
        entity.Property(e => e.CreatedAt).HasDefaultValueSql("now()").IgnorePropertyFromUpdate();
        entity.Property(x => x.Title).HasColumnType($"varchar({TypeNameMaxLength})").HasMaxLength(TypeNameMaxLength);
        entity.Property(x => x.Key).HasColumnType($"varchar({TypeNameMaxLength})").HasMaxLength(TypeNameMaxLength);
        entity.Property(x => x.Description).HasColumnType("text").HasMaxLength(TitleMaxLength);
        entity.Property(x => x.Tags).HasColumnType($"character varying({EntityDefaultConstants.TagMaxLength})[]");
        entity.Property(x => x.ModelName).HasColumnType($"varchar({TypeNameMaxLength})").HasMaxLength(TypeNameMaxLength);

        entity.OwnsMany(x => x.Variants, field => field.ToJson());
        entity.OwnsOne(x => x.Default, field => field.ToJson());
        entity.Property(x => x.Options).HasColumnType("jsonb").HasJsonConversion();
    }
}

public class NonPostMetaFieldEntityConfiguration : IEntityTypeConfiguration<NonPostMetaFieldEntity>
{
    public void Configure(EntityTypeBuilder<NonPostMetaFieldEntity> entity)
    {
        entity.HasBaseType((Type?)null);
        entity.ToTable("meta_fields", "public");
        entity.Ignore(x => x.PostTypeId);
        entity.Ignore(x => x.PostType);
        entity.Ignore(x => x.PostMetaValues);
        MetaFieldEntityConfiguration.ConfigureProperties(entity);

        entity.HasOne(x => x.UserType).WithMany(x => x.MetaFields)
            .HasForeignKey(x => x.UserTypeId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(x => new { x.UserTypeId, x.Key }).IsUnique();

        entity.HasOne(x => x.PostCategoryType).WithMany(x => x.MetaFields)
            .HasForeignKey(x => x.PostCategoryTypeId).OnDelete(DeleteBehavior.Cascade);
        entity.HasIndex(x => new { x.PostCategoryTypeId, x.Key }).IsUnique();
    }
}
