using System.Data;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Contracts.MetaFields;
using Mars.Contracts.Common;
using Mars.Contracts.Extensions;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Core.Utils;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Extensions;
using Mars.Data.Repositories.Mappings;
using Mars.Identity.Abstractions.Dto.Profile;
using Mars.Identity.Abstractions.Dto.SSO;
using Mars.Identity.Abstractions.Dto.Users;
using Mars.Identity.Abstractions.Dto.Users.Passwords;
using Mars.Identity.Abstractions.Repositories;
using Mars.Identity.Abstractions.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories;

internal class UserRepository : IUserRepository, IDisposable
{
    private readonly MarsDbContext _marsDbContext;
    private readonly UserManager<UserEntity> _userManager;
    private readonly ILookupNormalizer _lookupNormalizer;
    private readonly UserValueStorage _valueStorage;
    private readonly ISecurityStampCache _securityStampCache;
    private bool _disposed;

    IQueryable<UserEntity> _listAllQuery => _marsDbContext.Users.OrderByDescending(s => s.CreatedAt);

    public UserRepository(MarsDbContext marsDbContext, UserManager<UserEntity> userManager,
                            ILookupNormalizer lookupNormalizer, ISecurityStampCache securityStampCache)
    {
        _marsDbContext = marsDbContext;
        _userManager = userManager;
        _lookupNormalizer = lookupNormalizer;
        _securityStampCache = securityStampCache;
        _valueStorage = new(marsDbContext);
    }

    public async Task<UserSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await _marsDbContext.Users.AsNoTracking()
                                        .FirstOrDefaultAsync(s => s.Id == id, cancellationToken))?.ToSummary();

    private IQueryable<UserEntity> InternalDetail => _marsDbContext.Users.AsNoTracking()
        .Include(user => user.Roles)
        .Include(user => user.UserType);

    public Task<UserDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => ReadDetail(InternalDetail.Where(user => user.Id == id), UserMapping.ToDetail, cancellationToken);

    public Task<UserDetail?> GetDetailByUserName(string username, CancellationToken cancellationToken)
        => ReadDetail(InternalDetail.Where(user => user.UserName == username), UserMapping.ToDetail, cancellationToken);

    public Task<UserEditDetail?> GetUserEditDetail(Guid id, CancellationToken cancellationToken)
        => ReadDetail(InternalDetail.Include(user => user.UserType).ThenInclude(type => type.MetaFields)
            .Where(user => user.Id == id), UserMapping.ToEditDetail, cancellationToken);

    private Task<T?> ReadDetail<T>(IQueryable<UserEntity> query,
        Func<UserEntity, IReadOnlyList<MetaValueDetailDto>, T> map, CancellationToken cancellationToken) where T : class
        => ReadSnapshot<T?>(async () =>
        {
            var user = await query.FirstOrDefaultAsync(cancellationToken);
            if (user is null)
                return null;

            var values = await ReadValues([user.Id], cancellationToken);
            return map(user, values.GetValueOrDefault(user.Id) ?? []);
        }, cancellationToken);

    private async Task<T> ReadSnapshot<T>(Func<Task<T>> read, CancellationToken cancellationToken)
    {
        await using var transaction = _marsDbContext.Database.IsNpgsql() && _marsDbContext.Database.CurrentTransaction is null
            ? await _marsDbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;

        var result = await read();
        if (transaction is not null)
            await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MetaValueDetailDto>>> ReadValues(
        IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
        => _marsDbContext.Database.IsNpgsql()
            ? await _valueStorage.ReadAsync(ids, cancellationToken)
            : new Dictionary<Guid, IReadOnlyList<MetaValueDetailDto>>();

    public async Task<AuthorizedUserInformationDto?> GetAuthorizedUserInformation(string username, CancellationToken cancellationToken)
                                => (await _marsDbContext.Users.AsNoTracking()
                                        .Include(s => s.Roles)
                                        .FirstOrDefaultAsync(s => s.UserName == username, cancellationToken))
                                        ?.ToDto();

    public async Task<AuthorizedUserInformationDto?> GetAuthorizedUserInformation(Guid userId, CancellationToken cancellationToken)
                                => (await _marsDbContext.Users.AsNoTracking()
                                        .Include(s => s.Roles)
                                        .FirstOrDefaultAsync(s => s.Id == userId, cancellationToken))
                                        ?.ToDto();

    public async Task<Guid> Create(CreateUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        EnsureMetadataSupported(query.MetaValues);

        return await Write(async () =>
        {
            var userTypeId = await _marsDbContext.UserTypes.Where(type => type.TypeName == query.Type)
                .Select(type => type.Id).FirstAsync(cancellationToken);
            var user = query.ToEntity(userTypeId, _lookupNormalizer);
            var roles = await ResolveRoles(query.Roles, cancellationToken);
            user.Roles = roles;

            EnsureSucceeded(await _userManager.CreateAsync(user, query.Password), "cannot create user");
            if (query.MetaValues.Count > 0 && _marsDbContext.Database.IsNpgsql())
                await _valueStorage.ReplaceAsync(user.Id, userTypeId, query.MetaValues, cancellationToken);

            return user.Id;
        }, cancellationToken);
    }

    public async Task Update(UpdateUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));
        EnsureMetadataSupported(query.MetaValues);

        var entity = await Write(async () =>
        {
            var user = await _marsDbContext.Users.Include(user => user.UserType).Include(user => user.Roles)
                .FirstOrDefaultAsync(user => user.Id == query.Id, cancellationToken) ?? throw new NotFoundException();

            if (user.UserType.TypeName != query.Type)
            {
                var newTypeId = await _marsDbContext.UserTypes.Where(type => type.TypeName == query.Type)
                    .Select(type => type.Id).FirstAsync(cancellationToken);
                if (_marsDbContext.Database.IsNpgsql())
                    await _valueStorage.RemoveForTypeChangeAsync(user.Id, user.UserTypeId, cancellationToken);
                user.UserTypeId = newTypeId;
            }

            user.UpdateEntity(query, _lookupNormalizer);
            user.Roles = await ResolveRoles(query.Roles, cancellationToken);
            EnsureSucceeded(await _userManager.UpdateSecurityStampAsync(user), "cannot update user");
            if (_marsDbContext.Database.IsNpgsql())
                await _valueStorage.ReplaceAsync(user.Id, user.UserTypeId, query.MetaValues, cancellationToken);

            return user;
        }, cancellationToken);

        _securityStampCache.Mark(entity.Id, entity.SecurityStamp!);
    }

    private async Task<List<RoleEntity>> ResolveRoles(IEnumerable<string> roles, CancellationToken cancellationToken)
    {
        var names = roles.Select(_lookupNormalizer.NormalizeName).Distinct().ToArray();
        var found = await _marsDbContext.Roles.Where(role => names.Contains(role.NormalizedName)).ToListAsync(cancellationToken);
        if (found.Count != names.Length)
            throw new UserActionException("One or more user roles do not exist.");
        return found;
    }

    private void EnsureMetadataSupported(IReadOnlyCollection<ModifyMetaValueDetailQuery> values)
    {
        if (!_marsDbContext.Database.IsNpgsql() && values.Any(value => value.MetaField.Type != MetaFieldType.Query))
            throw new UserActionException("User meta values require PostgreSQL.");
    }

    private async Task<T> Write<T>(Func<Task<T>> write, CancellationToken cancellationToken)
    {
        await using var transaction = _marsDbContext.Database.IsNpgsql()
            ? await _marsDbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;

        try
        {
            var result = await write();
            if (transaction is not null)
                await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch (Exception error) when (error is PostgresException or DbUpdateException)
        {
            _marsDbContext.ChangeTracker.Clear();
            var postgres = error as PostgresException ?? error.InnerException as PostgresException;
            if (postgres?.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
                throw new ExpiredVersionTokenException("The user was changed by another operation.", error);
            if (postgres is { SchemaName: "user_data", SqlState: PostgresErrorCodes.ForeignKeyViolation })
                throw MarsValidationException.FromSingleError("MetaValues", "A user meta value refers to an item that does not exist.");
            throw;
        }
        catch
        {
            _marsDbContext.ChangeTracker.Clear();
            throw;
        }
    }

    private static void EnsureSucceeded(IdentityResult result, string message)
    {
        if (result.Succeeded)
            return;
        if (result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure)))
            throw new ExpiredVersionTokenException("The user was changed by another operation.");
        throw new UserActionException(message, result.Errors.Select(error => error.Description).ToArray());
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var entity = await _marsDbContext.Users.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);

        if (entity is null) throw new NotFoundException();

        _marsDbContext.Remove(entity);
        await _marsDbContext.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Throws if this class has been disposed.
    /// </summary>
    protected void ThrowIfDisposed()
    {
        ObjectDisposedThrowHelper.ThrowIf(_disposed, this);
    }

    /// <summary>
    /// Dispose the store
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
    }

    private IQueryable<UserEntity> ListAllInternal(ListAllUserQuery query)
    {
        var list = _listAllQuery.AsNoTracking();

        if (query.Ids is { Count: > 0 })
        {
            list = list.Where(u => query.Ids.Contains(u.Id));
        }

        if (query.InRoles is { Count: > 0 })
        {
            list = list.Where(u => u.Roles!.Any(r => query.InRoles.Contains(r.Name)));
        }

        return list;
    }

    public async Task<IReadOnlyCollection<UserSummary>> ListAll(ListAllUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return (await ListAllInternal(query)
                    .ToListAsync(cancellationToken))
                    .ToSummaryList();
    }

    public Task<IReadOnlyCollection<UserDetail>> ListAllDetail(ListAllUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return ReadSnapshot<IReadOnlyCollection<UserDetail>>(async () =>
        {
            var users = await ListAllInternal(query).Include(user => user.Roles).Include(user => user.UserType)
                .ToListAsync(cancellationToken);
            var values = await ReadValues(users.Select(user => user.Id).ToArray(), cancellationToken);
            return users.Select(user => user.ToDetail(values.GetValueOrDefault(user.Id) ?? [])).ToArray();
        }, cancellationToken);
    }

    private IQueryable<UserEntity> ListAllInternal(ListUserQuery query)
    {
        var queryable = _listAllQuery.AsNoTracking()
                            .Include(s => s.UserType)
                            .Where(s => query.Search == null
                                    || (s.Id.ToString() == query.Search
                                        || (s.UserName != null && EF.Functions.ILike(s.UserName, $"%{query.Search}%"))
                                        || EF.Functions.ILike(s.FirstName, $"%{query.Search}%")
                                        || EF.Functions.ILike(s.LastName, $"%{query.Search}%")
                                       ));

        //if (query.Sort is not null && query.Sort.TrimStart('-').Equals("Role", StringComparison.OrdinalIgnoreCase))
        //{
        //    var isDescending = query.Sort.StartsWith('-');
        //    query = query with { Sort = null };
        //    queryable = queryable.Include(s => s.Roles);
        //    queryable = isDescending ? queryable.OrderByDescending(s => EF.Functions. s.Roles.FirstOrDefault);
        //}

        if (query.Roles?.Any() ?? false)
        {
            queryable = queryable.Include(s => s.Roles)
                                    .Where(entity => entity.Roles!.Any(role => query.Roles.Contains(role.Name)));
        }

        if (query.CreatedFrom is not null)
        {
            var createdFrom = query.CreatedFrom.Value;
            queryable = queryable.Where(s => s.CreatedAt >= createdFrom);
        }

        return queryable;
    }

    private IQueryable<UserEntity> ListAllDetailInternal(ListUserQuery query)
        => ListAllInternal(query).Include(s => s.Roles)
                                    .Include(s => s.UserType);

    public async Task<ListDataResult<UserSummary>> List(ListUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = ListAllInternal(query);

        var list = await queryable.ToListDataResult(query, cancellationToken);

        return list.ToMap(UserMapping.ToSummaryList);

    }

    public Task<ListDataResult<UserDetail>> ListDetail(ListUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return ReadSnapshot(async () =>
        {
            var list = await ListAllDetailInternal(query).ToListDataResult(query, cancellationToken);
            var values = await ReadValues(list.Items.Select(user => user.Id).ToArray(), cancellationToken);
            return list.ToMap(user => user.ToDetail(values.GetValueOrDefault(user.Id) ?? []));
        }, cancellationToken);
    }

    public async Task<PagingResult<UserSummary>> ListTable(ListUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var queryable = ListAllInternal(query);

        var list = await queryable.ToPagingResult(query, cancellationToken);

        return list.ToMap(UserMapping.ToSummaryList);

    }

    public Task<PagingResult<UserDetail>> ListTableDetail(ListUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        return ReadSnapshot(async () =>
        {
            var page = await ListAllDetailInternal(query).ToPagingResult(query, cancellationToken);
            var values = await ReadValues(page.Items.Select(user => user.Id).ToArray(), cancellationToken);
            return page.ToMap(user => user.ToDetail(values.GetValueOrDefault(user.Id) ?? []));
        }, cancellationToken);
    }

    public async Task<int> DeleteMany(DeleteManyUserQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var users = _marsDbContext.Users.Where(user => query.Ids.Contains(user.Id));
        if (_marsDbContext.Database.IsRelational())
            return await users.ExecuteDeleteAsync(cancellationToken);

        var entities = await users.ToListAsync(cancellationToken);
        _marsDbContext.RemoveRange(entities);
        await _marsDbContext.SaveChangesAsync(cancellationToken);
        return entities.Count;
    }

    // -----------------------

    public async Task<UserActionResult> SetPassword(SetUserPasswordQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var user = await _userManager.FindByEmailAsync(query.Username) ?? await _userManager.FindByNameAsync(query.Username) ?? throw new NotFoundException();

        var removeResult = await _userManager.RemovePasswordAsync(user);
        var addResult = await _userManager.AddPasswordAsync(user, query.NewPassword);

        return UserActionResult.Success("Пароль успешно изменен");
    }

    public async Task<UserActionResult> SetPassword(SetUserPasswordByIdQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var user = await _userManager.FindByIdAsync(query.UserId.ToString()) ?? throw new NotFoundException();

        var removeResult = await _userManager.RemovePasswordAsync(user);
        var addResult = await _userManager.AddPasswordAsync(user, query.NewPassword);

        return UserActionResult.Success("Пароль успешно изменен");
    }

    public Task<UserProfileDto?> UserProfile(Guid id, CancellationToken cancellationToken)
        => ReadDetail(InternalDetail.Where(user => user.Id == id), UserMapping.ToProfile, cancellationToken);

    public async Task<UserActionResult> UpdateUserRoles(Guid userId, IReadOnlyCollection<string> roles, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        var user = await Write(async () =>
        {
            var entity = await _marsDbContext.Users.Include(user => user.Roles)
                .FirstOrDefaultAsync(user => user.Id == userId, cancellationToken) ?? throw new NotFoundException();

            entity.Roles = await ResolveRoles(roles, cancellationToken);
            EnsureSucceeded(await _userManager.UpdateSecurityStampAsync(entity), "cannot update user roles");
            return entity;
        }, cancellationToken);

        _securityStampCache.Mark(user.Id, user.SecurityStamp!);
        return UserActionResult.Success("успешно");
    }

    public Task<bool> UserNameExistAsync(string username, CancellationToken cancellationToken)
                                => _marsDbContext.Users.AnyAsync(s => s.UserName == username, cancellationToken);
    public Task<bool> UsernameIsAlreadyTakenByAnotherUser(string newUsername, Guid userId, CancellationToken cancellationToken)
                                => _marsDbContext.Users.AnyAsync(s => s.UserName == newUsername && s.Id != userId, cancellationToken);

    public async Task<AuthorizedUserInformationDto?> FindByEmailAsync(string email, CancellationToken cancellationToken)
                                => (await InternalDetail
                                        .FirstOrDefaultAsync(s => s.Email == email, cancellationToken))
                                        ?.ToDto();

    public async Task<AuthorizedUserInformationDto> RemoteUserUpsert(UpsertUserRemoteDataQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(query, nameof(query));

        var (user, stampChanged) = await Write(async () =>
        {
            var userId = await _marsDbContext.UserLogins
                .Where(login => login.LoginProvider == query.Prodvider.ProviderSlug && login.ProviderKey == query.ExternalKey)
                .Select(login => (Guid?)login.UserId).FirstOrDefaultAsync(cancellationToken);

            var availableRoles = await _marsDbContext.Roles.Select(role => role.Name!).ToListAsync(cancellationToken);
            var setupRoles = availableRoles.Intersect(query.Roles, StringComparer.OrdinalIgnoreCase).ToArray();

            if (userId is null)
            {
                var userTypeId = await _marsDbContext.UserTypes.Select(type => type.Id).FirstAsync(cancellationToken);
                var preferredUserName = UserMapping.EmailLocalPart(query.PreferredUserName ?? query.Email)!;
                var isBusy = UsernameBlacklistValidator.IsBlacklisted(preferredUserName)
                    || await _marsDbContext.Users.AnyAsync(user => user.UserName == preferredUserName, cancellationToken);
                if (isBusy)
                    preferredUserName = Guid.TryParse(query.ExternalKey, out var id) ? id.ToString("N") : Guid.NewGuid().ToString("N");

                var newUser = (query with { PreferredUserName = preferredUserName }).ToEntity(userTypeId, _lookupNormalizer);
                newUser.Roles = await ResolveRoles(setupRoles, cancellationToken);
                EnsureSucceeded(await _userManager.CreateAsync(newUser, Guid.NewGuid().ToString("N")), "cannot create user");
                var login = new UserLoginInfo(query.Prodvider.ProviderSlug, query.ExternalKey, query.Prodvider.DisplayName);
                EnsureSucceeded(await _userManager.AddLoginAsync(newUser, login), "cannot add external login");
                return (newUser, false);
            }

            var entity = await _marsDbContext.Users.Include(user => user.Roles)
                .FirstAsync(user => user.Id == userId, cancellationToken);
            var changed = entity.UserInfoHasChanges(query, setupRoles);
            if (changed)
            {
                entity.UpdateEntity(query);
                entity.Roles = await ResolveRoles(setupRoles, cancellationToken);
                EnsureSucceeded(await _userManager.UpdateSecurityStampAsync(entity), "cannot update user");
            }

            return (entity, changed);
        }, cancellationToken);

        if (stampChanged)
            _securityStampCache.Mark(user.Id, user.SecurityStamp!);
        return user.ToDto();
    }
}
