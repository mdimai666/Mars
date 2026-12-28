using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Data.Contexts;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Mars.Cms.Host.Kpi;

public class MetaValuesTotalKpiHandler : IKpiHandler
{
    public string Key => PostTypeKpiKeys.MetaValues;
    public string CacheKey => $"kpi:{PostTypeKpiKeys.MetaValues}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly IMarsDbContextFactory _factory;
    private readonly IMemoryCache _cache;

    public MetaValuesTotalKpiHandler(IMarsDbContextFactory factory, IMemoryCache cache, IEventManager eventManager)
    {
        _factory = factory;
        _cache = cache;

        eventManager.AddEventListener(eventManager.Defaults.PostAnyOperation(), _ => _cache.Remove(CacheKey));
    }

    public Task<KpiResult> GetAsync(CancellationToken cancellationToken)
    {
        return _cache.GetOrCreateAsync(
            CacheKey,
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                using var context = _factory.CreateInstance();
                var totalCount = context.Database.IsNpgsql()
                    ? await context.Database.SqlQueryRaw<int>("SELECT count(*)::integer AS \"Value\" FROM cms.post_field_entries")
                        .SingleAsync(cancellationToken)
                    : await context.PostMetaValues.CountAsync(cancellationToken);
                return new KpiResult(Key, totalCount, Key);
            })!;
    }
}
