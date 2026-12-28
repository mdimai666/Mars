using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Data.Repositories;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Cms.Host.Kpi;

public class PostTypesComponentKpiHandler : IKpiHandler
{
    public string Key => PostTypeKpiKeys.ComponentTypes;
    public string CacheKey => $"kpi:{PostTypeKpiKeys.ComponentTypes}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMemoryCache _cache;

    public PostTypesComponentKpiHandler(IServiceScopeFactory scopeFactory, IMemoryCache cache, IEventManager eventManager)
    {
        _scopeFactory = scopeFactory;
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
                using var scope = _scopeFactory.CreateScope();
                var statistics = scope.ServiceProvider.GetRequiredService<CmsStatisticsRepository>();
                var totalCount = await statistics.CountPostTypes(true, cancellationToken);
                return new KpiResult(Key, totalCount, Key);
            })!;
    }
}
