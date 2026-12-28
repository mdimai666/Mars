using Mars.Cms.Abstractions.Repositories;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class MetaSequenceRepository(NpgsqlDataSource source, CmsUserContext context) : IMetaSequenceRepository
{
    private bool _disposed;

    public Task<long> NextValueAsync(Guid metaFieldId, string scopeKey, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<long>("SELECT cms.write_meta_sequence($1::jsonb, $2, $3, NULL)",
            cancellationToken, context.Serialize(), metaFieldId, scopeKey);
    }

    public void Dispose() => _disposed = true;
}
