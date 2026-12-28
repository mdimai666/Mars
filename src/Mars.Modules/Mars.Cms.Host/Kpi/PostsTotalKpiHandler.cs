using Mars.Cms.Contracts.Posts;
using Mars.Contracts.Common;
using Mars.Data.Repositories;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Cms.Host.Kpi;

public class PostsTotalKpiHandler : IParameterizedKpiHandler
{
    public string Key => PostKpiKeys.Total;
    public string CacheKey => $"kpi:{PostKpiKeys.Total}";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMemoryCache _cache;

    public PostsTotalKpiHandler(IServiceScopeFactory scopeFactory, IMemoryCache cache, IEventManager eventManager)
    {
        _scopeFactory = scopeFactory;
        _cache = cache;

        // события записей пер-тип (entity.post/{typeName}/add|delete) — сбрасываем глобальный ключ
        // и ключ типа из топика; wildcard-подписка в конструкторе (паттерн MetaValuesTotalKpiHandler)
        eventManager.AddEventListener(eventManager.Defaults.PostAnyOperation(), payload =>
        {
            _cache.Remove(CacheKey);

            var typeName = TypeNameFromTopic(payload.Topic);
            if (typeName is not null)
                _cache.Remove($"{CacheKey}:{typeName}");
        });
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
                var totalCount = await statistics.CountPosts(null, cancellationToken);
                return new KpiResult(Key, totalCount, Key);
            })!;
    }

    public Task<KpiResult> GetAsync(string parameter, CancellationToken cancellationToken)
    {
        return _cache.GetOrCreateAsync(
            $"{CacheKey}:{parameter}",
            async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = CacheDuration;
                using var scope = _scopeFactory.CreateScope();
                var statistics = scope.ServiceProvider.GetRequiredService<CmsStatisticsRepository>();
                var totalCount = await statistics.CountPosts(parameter, cancellationToken);
                return new KpiResult(PostKpiKeys.TotalFor(parameter), totalCount, Key);
            })!;
    }

    /// <summary>Тип записи из топика "entity.post/{typeName}/{operation}"</summary>
    static string? TypeNameFromTopic(string topic)
    {
        var parts = topic.Split('/');
        return parts.Length >= 3 ? parts[1] : null;
    }
}
