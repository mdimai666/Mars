using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Repositories;

namespace Mars.Cms.Host.Handlers;

/// <summary>
/// Уникальность значений мета-полей категорий (домен <see cref="MetaValueOwnerCatalog.PostCategory"/>)
/// </summary>
internal class PostCategoryMetaValueUniquenessProvider(PostMetadataRepository metadata) : IMetaValueUniquenessProvider
{
    public ValueTask<bool> IsOccupiedAsync(MetaFieldDto field, object? value, Guid? excludeOwnerId, CancellationToken cancellationToken)
        => metadata.IsOccupiedAsync(category: true, field.Id, field.Type, value, excludeOwnerId, cancellationToken);
}
