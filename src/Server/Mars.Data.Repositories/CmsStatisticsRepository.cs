using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

public sealed class CmsStatisticsRepository(NpgsqlDataSource source)
{
    public Task<int> CountPosts(string? type, CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_posts($1::text)", cancellationToken, type);

    public Task<int> CountCategories(string? postType, CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_post_categories($1::text)", cancellationToken, postType);

    public Task<int> CountCategoryTypes(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT count(*)::integer FROM cms.read_post_category_types(NULL, NULL, NULL)", cancellationToken);

    public Task<int> CountPostTypes(bool componentsOnly, CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT count(*)::integer FROM cms.read_post_types() WHERE NOT $1 OR visibility = 1",
            cancellationToken, componentsOnly);

    public Task<int> CountPostFields(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_post_type_fields()", cancellationToken);

    public Task<int> CountPostValues(CancellationToken cancellationToken)
        => source.ScalarAsync<int>("SELECT cms.count_post_values()", cancellationToken);
}
