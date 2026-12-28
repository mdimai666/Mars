using System.Diagnostics;
using Mars.Core.Exceptions;
using Mars.Data.Entities;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Mars.Data.Contexts.Abstractions;

/* see ideas
 https://github.com/dotnet/efcore/issues/26348#issuecomment-1173790018
 */

public abstract class PluginDbContextBase : IdentityDbContext<UserEntity, RoleEntity, Guid,
                UserClaimEntity, UserRoleEntity, UserLoginEntity, RoleClaimEntity, UserTokenEntity, UserPasskeyEntity>//, IMarsDbContext
{
    public const string PluginEFMigrationsHistoryTable = "__PluginEFMigrationsHistory";

    /// <summary>
    /// each plugin will be placed in a separate scheme by name
    /// <para />
    /// should be - <b>CompanyName.PluginName</b>
    /// </summary>
    public abstract string SchemaName { get; }

    #region baseDbContext
    private readonly DbContextOptions _options;
    public bool IsPooled { get; }

    //--------Asp.Net defaults----------

    public override DbSet<UserEntity> Users { get; set; } = default!;
    public virtual DbSet<UserTypeEntity> UserTypes { get; set; } = default!;
    public override DbSet<RoleEntity> Roles { get; set; } = default!;
    public override DbSet<UserClaimEntity> UserClaims { get; set; } = default!;
    public override DbSet<UserRoleEntity> UserRoles { get; set; } = default!;
    public override DbSet<UserLoginEntity> UserLogins { get; set; } = default!;
    public override DbSet<RoleClaimEntity> RoleClaims { get; set; } = default!;
    public override DbSet<UserTokenEntity> UserTokens { get; set; } = default!;
    public override DbSet<UserPasskeyEntity> UserPasskeys { get; set; } = default!;

    //--------CORE----------
    public virtual DbSet<OptionEntity> Options { get; set; } = default!;
    public virtual DbSet<FileEntity> Files { get; set; } = default!;
    public virtual DbSet<MediaFolderEntity> MediaFolders { get; set; } = default!;

    //--------USER----------
    public virtual DbSet<UserMetaValueEntity> UserMetaValues { get; set; } = default!;
    public virtual DbSet<UserApiKeyEntity> UserApiKeys { get; set; } = default!;

    #endregion

    public PluginDbContextBase(DbContextOptions options) : base(options)
    {
        if (string.IsNullOrWhiteSpace(SchemaName))
            throw new ArgumentNullException("SchemaName name must be set");

        _options = options;
#if DEBUG
        Console.WriteLine($"new {GetType().Name}()");
#endif
        SaveChangesFailed += MarsDbContext_SaveChangesFailed;

        var infra = this.GetInfrastructure();
        var type = typeof(IDbContextFactory<>).MakeGenericType(GetType());
        IsPooled = infra.GetService(type) != null;
    }

    [DebuggerStepThrough]
    private void MarsDbContext_SaveChangesFailed(object? sender, SaveChangesFailedEventArgs e)
    {
        if (e.Exception is DbUpdateConcurrencyException)
        {
            throw new ExpiredVersionTokenException("VersionToken Expired", e.Exception);
        }
        throw e.Exception;
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);

    }

    public static IEnumerable<Type> ListMarsAllEntities()
    {
        var entitiesNamespace = typeof(UserEntity).Namespace!;
        return typeof(UserEntity).Assembly.GetTypes().Where(t => t.Namespace?.StartsWith(entitiesNamespace) ?? false);
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        builder.HasDefaultSchema(SchemaName);

        //ApplyConfigurationsFromAssembly
        var extension = _options.GetExtension<MarsDbContextOptionExtension>();
        var factory = extension.Factory;
        factory.OnModelCreating(builder);

        // CMS content is accessed through its repositories rather than the plugin context.
        Type[] cmsTypes =
        [
            typeof(PostEntity), typeof(PostTypeEntity), typeof(PostStatusEntity), typeof(MetaFieldEntity),
            typeof(PostMetaValueEntity), typeof(PostTypePresentationEntity), typeof(PostCategoryEntity),
            typeof(PostCategoryTypeEntity), typeof(PostCategoryMetaValueEntity), typeof(PostFilesEntity),
            typeof(PostPostCategoriesEntity), typeof(NavMenuEntity), typeof(FeedbackEntity),
        ];
        foreach (var type in cmsTypes)
            builder.Ignore(type);
        foreach (var entityType in ListMarsAllEntities())
        {
            var entity = builder.Model.FindEntityType(entityType);
            if (entity?.GetTableName() is not string tableName) continue;

            var schema = entity.GetSchema();
            builder.Entity(entityType).ToTable(tableName, schema == SchemaName ? "public" : schema, table => table.ExcludeFromMigrations());
        }

        //OnModelCreatingPartial(builder);
    }

    //partial void OnModelCreatingPartial(ModelBuilder modelBuilder);

}
