using System.Text.Json;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Repositories;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class PostQueryRepository(NpgsqlDataSource source, CmsUserContext context) : IPostQueryRepository
{
    public async Task<IReadOnlyCollection<PostQueryModel>> ReadAsync(string? type, Guid[] ids, CancellationToken cancellationToken,
        bool includeMeta = true)
    {
        await using var command = source.CreateCommand("""
            SELECT value::text FROM cms.read_posts_for_query($1::jsonb, $2::text, $3::uuid[], $4) AS value
            """, context.Serialize(), type, ids, includeMeta);
        return await CmsSql.ReadAsync(command,
            row => JsonSerializer.Deserialize<PostQueryModel>(row.GetString(0), CmsMetaJson.Options)!, cancellationToken);
    }
}
