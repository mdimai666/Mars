using System.Diagnostics;
using Mars.Core.Exceptions;
using Mars.Data.Contexts.Abstractions;
using Mars.Data.Entities;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mars.Data.Contexts;

public partial class MarsDbContext : IdentityDbContext<UserEntity, RoleEntity, Guid,
                UserClaimEntity, UserRoleEntity, UserLoginEntity, RoleClaimEntity, UserTokenEntity, UserPasskeyEntity>
{
    private readonly DbContextOptions<MarsDbContext> _options;
    private readonly ILogger _logger;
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
    public override DbSet<UserPasskeyEntity> UserPasskeys { get; set; } = default!; //TODO: Реализовать, пока не используется.

    //--------CORE----------
    public virtual DbSet<OptionEntity> Options { get; set; } = default!;
    public virtual DbSet<FileEntity> Files { get; set; } = default!;
    public virtual DbSet<MediaFolderEntity> MediaFolders { get; set; } = default!;

    //--------POST----------
    public virtual DbSet<PostEntity> Posts { get; set; } = default!;
    public virtual DbSet<PostTypeEntity> PostTypes { get; set; } = default!;
    public virtual DbSet<PostStatusEntity> PostStatuses { get; set; } = default!;
    public virtual DbSet<MetaFieldEntity> MetaFields { get; set; } = default!;
    public virtual DbSet<NonPostMetaFieldEntity> NonPostMetaFields { get; set; } = default!;
    public virtual DbSet<PostMetaValueEntity> PostMetaValues { get; set; } = default!;
    public virtual DbSet<PostTypePresentationEntity> PostTypePresentations { get; set; } = default!;
    public virtual DbSet<MetaSequenceEntity> MetaSequences { get; set; } = default!;

    //--------POST categories----------
    public virtual DbSet<PostCategoryEntity> PostCategories { get; set; } = default!;
    public virtual DbSet<PostCategoryTypeEntity> PostCategoryTypes { get; set; } = default!;
    public virtual DbSet<PostCategoryMetaValueEntity> PostCategoryMetaValues { get; set; } = default!;

    //--------USER----------
    public virtual DbSet<UserMetaValueEntity> UserMetaValues { get; set; } = default!;
    public virtual DbSet<UserApiKeyEntity> UserApiKeys { get; set; } = default!;

    //--------X----------
    public virtual DbSet<NavMenuEntity> NavMenus { get; set; } = default!;
    public virtual DbSet<FeedbackEntity> Feedbacks { get; set; } = default!;

    public MarsDbContext(DbContextOptions<MarsDbContext> options) : base(options)
    {
        _options = options;
        SaveChangesFailed += MarsDbContext_SaveChangesFailed;

        var infra = this.GetInfrastructure();
        _logger = infra.GetService<ILoggerFactory>()?.CreateLogger(GetType()) ?? NullLogger.Instance;
        _logger.LogDebug("new {ContextName}()", GetType().Name);

        //var type = typeof(IDbContextFactory<>).MakeGenericType(GetType());
        IsPooled = infra.GetService<IDbContextFactory<MarsDbContext>>() != null;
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

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        //ApplyConfigurationsFromAssembly
        var extension = _options.GetExtension<MarsDbContextOptionExtension>();
        var factory = extension.Factory;
        factory.OnModelCreating(builder);

        if (typeof(PluginDbContextBase).IsAssignableFrom(GetType()))
            _logger.LogDebug("PLUGIN>>EF+init>{ContextName}", GetType().Name);

        OnModelCreatingPartial(builder);
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);

    public IQueryable<PostMetaValueEntity> ReadCmsPostMetaValues(Guid[] postIds, Guid[]? fieldIds, bool retainUnresolvedReferences)
        => FromExpression(() => ReadCmsPostMetaValues(postIds, fieldIds, retainUnresolvedReferences));

    public void ChangeTrackerClearIfPooled()
    {
        if (IsPooled) ChangeTracker.Clear();
    }
}
