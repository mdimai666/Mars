using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using static Mars.Data.Constants.EntityDefaultConstants;

namespace Mars.Data.PostgreSQL.Configurations;

public class RoleClaimEntityConfiguration : IEntityTypeConfiguration<RoleClaimEntity>
{
    public void Configure(EntityTypeBuilder<RoleClaimEntity> entity)
    {
        entity.ToTable("role_claims", "core");

        entity.Property(x => x.ClaimType).HasColumnType($"varchar({DefaultShortValueMaxLength})");
        entity.Property(x => x.ClaimValue).HasColumnType($"varchar({DefaultShortValueMaxLength})");

    }
}
