using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Contexts;
using Mars.Data.Repositories.Helpers;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Handlers;

/// <summary>
/// Уникальность значений мета-полей постов (домен <see cref="MetaValueOwnerCatalog.Post"/>)
/// </summary>
internal class PostMetaValueUniquenessProvider(MarsDbContext marsDbContext) : IMetaValueUniquenessProvider
{
    public ValueTask<bool> IsOccupiedAsync(MetaFieldDto field, object? value, Guid? excludeOwnerId, CancellationToken cancellationToken)
    {
        var values = marsDbContext.Database.IsNpgsql()
            ? PostMetaValueReader.QueryField(marsDbContext, field.Id)
            : marsDbContext.PostMetaValues.Where(value => value.MetaFieldId == field.Id);
        if (excludeOwnerId is Guid ownerId)
            values = values.Where(v => v.PostId != ownerId);

        return MetaValueUniquenessTool.CheckAsync(values, field, value, cancellationToken);
    }
}
