using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Data.Repositories;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.Extensions.Caching.Memory;

namespace Mars.Cms.Host.Kpi;

public class MetaFieldsTotalKpiHandler : IKpiHandler
{
    public string Key => PostTypeKpiKeys.MetaFields;
    public string CacheKey => $"kpi:{PostTypeKpiKeys.MetaFields}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly CmsStatisticsRepository _statistics;
    private readonly IMemoryCache _cache;

    public MetaFieldsTotalKpiHandler(CmsStatisticsRepository statistics, IMemoryCache cache, IEventManager eventManager)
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
                var totalCount = await _statistics.CountPostFields(cancellationToken);
                return new KpiResult(Key, totalCount, Key);
            })!;
    }
}
