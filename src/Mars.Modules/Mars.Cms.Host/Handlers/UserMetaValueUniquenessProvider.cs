using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Contexts;
using Mars.Data.Repositories;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Handlers;

/// <summary>
/// Уникальность значений мета-полей пользователей (домен <see cref="MetaValueOwnerCatalog.User"/>)
/// </summary>
internal class UserMetaValueUniquenessProvider(MarsDbContext marsDbContext) : IMetaValueUniquenessProvider
{
    public ValueTask<bool> IsOccupiedAsync(MetaFieldDto field, object? value, Guid? excludeOwnerId, CancellationToken cancellationToken)
        => marsDbContext.Database.IsNpgsql()
            ? new UserValueStorage(marsDbContext).IsOccupiedAsync(field, value, excludeOwnerId, cancellationToken)
            : ValueTask.FromResult(false);
}
