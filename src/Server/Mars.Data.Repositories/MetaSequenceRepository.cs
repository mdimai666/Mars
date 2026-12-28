using Mars.Cms.Abstractions.Repositories;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class MetaSequenceRepository(NpgsqlDataSource source, CmsUserContext context) : IMetaSequenceRepository
{
    private bool _disposed;

    public Task<long> NextValueAsync(Guid metaFieldId, string scopeKey, CancellationToken cancellationToken)
        => WriteAsync(metaFieldId, scopeKey, null, cancellationToken);

    public async Task SetValueAsync(Guid metaFieldId, string scopeKey, long value, CancellationToken cancellationToken)
        => await WriteAsync(metaFieldId, scopeKey, value, cancellationToken);

    private Task<long> WriteAsync(Guid fieldId, string scopeKey, long? value, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<long>("SELECT cms.write_meta_sequence($1::jsonb, $2, $3, $4::bigint)",
            cancellationToken, context.Serialize(), fieldId, scopeKey, value);
    }

    public void Dispose() => _disposed = true;
}
