using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

public sealed class CmsStatisticsRepository(NpgsqlDataSource source, CmsUserContext context)
{
    public Task<int> CountPosts(string? type, CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_posts($1::jsonb, $2::text)", cancellationToken, context.Serialize(), type);

    public Task<int> CountCategories(string? postType, CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_post_categories($1::jsonb, $2::text)", cancellationToken, context.Serialize(), postType);

    public Task<int> CountCategoryTypes(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT count(*)::integer FROM cms.read_post_category_types($1::jsonb, NULL, NULL, NULL)", cancellationToken, context.Serialize());

    public Task<int> CountPostTypes(bool componentsOnly, CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT count(*)::integer FROM cms.read_post_types($1::jsonb) WHERE NOT $2 OR visibility = 1",
            cancellationToken, context.Serialize(), componentsOnly);

    public Task<int> CountPostFields(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_post_type_fields($1::jsonb)", cancellationToken, context.Serialize());

    public Task<int> CountPostValues(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_post_values($1::jsonb)", cancellationToken, context.Serialize());
}
