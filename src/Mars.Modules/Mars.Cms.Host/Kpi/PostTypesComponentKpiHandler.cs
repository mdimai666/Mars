using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Data.Repositories;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.Extensions.Caching.Memory;

namespace Mars.Cms.Host.Kpi;

public class PostTypesComponentKpiHandler : IKpiHandler
{
    public string Key => PostTypeKpiKeys.ComponentTypes;
    public string CacheKey => $"kpi:{PostTypeKpiKeys.ComponentTypes}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly CmsStatisticsRepository _statistics;
    private readonly IMemoryCache _cache;

    public PostTypesComponentKpiHandler(CmsStatisticsRepository statistics, IMemoryCache cache, IEventManager eventManager)
    {
        _statistics = statistics;
        _cache = cache;

        eventManager.AddEventListener(eventManager.Defaults.PostTypeAnyOperation(), _ => _cache.Remove(CacheKey));
    }

    public Task<KpiResult> GetAsync(CancellationToken cancellationToken)
    {
        return _cache.GetOrCreateAsync(
            CacheKey,
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                var totalCount = await _statistics.CountPostTypes(true, cancellationToken);
                return new KpiResult(Key, totalCount, Key);
            })!;
    }
}
