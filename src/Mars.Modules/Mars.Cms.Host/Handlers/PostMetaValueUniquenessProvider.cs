using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Services;
using Mars.Data.Repositories;

namespace Mars.Cms.Host.Handlers;

/// <summary>
/// Уникальность значений мета-полей постов (домен <see cref="MetaValueOwnerCatalog.Post"/>)
/// </summary>
internal class PostMetaValueUniquenessProvider(PostMetadataRepository metadata) : IMetaValueUniquenessProvider
{
    public ValueTask<bool> IsOccupiedAsync(MetaFieldDto field, object? value, Guid? excludeOwnerId, CancellationToken cancellationToken)
        => metadata.IsOccupiedAsync(category: false, field.Id, field.Type, value, excludeOwnerId, cancellationToken);
}
