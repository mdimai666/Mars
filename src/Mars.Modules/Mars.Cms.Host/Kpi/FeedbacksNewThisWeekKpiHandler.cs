using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.Feedbacks;
using Mars.Contracts.Common;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Cms.Host.Kpi;

public class FeedbacksNewThisWeekKpiHandler : IKpiHandler
{
    public string Key => FeedbackKpiKeys.NewThisWeek;
    public string CacheKey => $"kpi:{FeedbackKpiKeys.NewThisWeek}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMemoryCache _cache;

    public FeedbacksNewThisWeekKpiHandler(IServiceScopeFactory scopeFactory, IMemoryCache cache, IEventManager eventManager)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;

        eventManager.AddEventListener(eventManager.Defaults.FeedbackAdd(), _ => _cache.Remove(CacheKey));
        eventManager.AddEventListener(eventManager.Defaults.FeedbackDelete(), _ => _cache.Remove(CacheKey));
    }

    public Task<KpiResult> GetAsync(CancellationToken cancellationToken)
    {
        return _cache.GetOrCreateAsync(
            CacheKey,
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                var now = DateTimeOffset.Now;
                var daysSinceMonday = ((int)now.DayOfWeek + 6) % 7;
                var weekStart = new DateTimeOffset(now.Date.AddDays(-daysSinceMonday), now.Offset);
                using var scope = _scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<IFeedbackRepository>();
                var totalCount = await repository.Count(null, weekStart, cancellationToken);
                return new KpiResult(Key, totalCount, Key);
            })!;
    }
}
