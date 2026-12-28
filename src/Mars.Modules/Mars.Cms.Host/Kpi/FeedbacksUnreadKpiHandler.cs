using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.Feedbacks;
using Mars.Contracts.Common;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Cms.Host.Kpi;

public class FeedbacksUnreadKpiHandler : IKpiHandler
{
    public string Key => FeedbackKpiKeys.Unread;
    public string CacheKey => $"kpi:{FeedbackKpiKeys.Unread}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMemoryCache _cache;

    public FeedbacksUnreadKpiHandler(IServiceScopeFactory scopeFactory, IMemoryCache cache, IEventManager eventManager)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;

        eventManager.AddEventListener(eventManager.Defaults.FeedbackAdd(), _ => _cache.Remove(CacheKey));
        eventManager.AddEventListener(eventManager.Defaults.FeedbackDelete(), _ => _cache.Remove(CacheKey));
        eventManager.AddEventListener(eventManager.Defaults.FeedbackRead(), _ => _cache.Remove(CacheKey));
    }

    public Task<KpiResult> GetAsync(CancellationToken cancellationToken)
    {
        return _cache.GetOrCreateAsync(
            CacheKey,
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                using var scope = _scopeFactory.CreateScope();
                var repository = scope.ServiceProvider.GetRequiredService<IFeedbackRepository>();
                var unreadCount = await repository.Count(false, null, cancellationToken);
                return new KpiResult(Key, unreadCount, Key);
            })!;
    }
}