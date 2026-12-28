using FluentAssertions;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Contracts.Feedbacks;
using Mars.Cms.Host.Kpi;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Mars.Server.Managers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Mars.Server.Tests.Feedbacks;

public class FeedbacksUnreadKpiHandlerTests : IDisposable
{
    private readonly ServiceProvider _services;
    private int _unread;
    private readonly MemoryCache _cache;
    private readonly EventManager _eventManager;
    private readonly FeedbacksUnreadKpiHandler _handler;

    public FeedbacksUnreadKpiHandlerTests()
    {
        var repository = Substitute.For<IFeedbackRepository>();
        repository.Count(false, null, Arg.Any<CancellationToken>()).Returns(_ => _unread);
        _services = new ServiceCollection().AddScoped(_ => repository).BuildServiceProvider();
        _cache = new MemoryCache(new MemoryCacheOptions());
        _eventManager = new EventManager();
        _handler = new FeedbacksUnreadKpiHandler(_services.GetRequiredService<IServiceScopeFactory>(), _cache, _eventManager);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _services.Dispose();
    }

    [Fact]
    public async Task GetAsync_ReturnsUnreadRepositoryCount()
    {
        // Arrange
        _unread++;
        _unread++;

        // Act
        var result = await _handler.GetAsync(CancellationToken.None);

        // Assert
        result.Key.Should().Be(FeedbackKpiKeys.Unread);
        result.Value.Should().Be(2);
        result.Label.Should().Be(FeedbackKpiKeys.Unread);
    }

    [Fact]
    public async Task GetAsync_ValueIsCached()
    {
        // Arrange
        _unread++;
        var first = await _handler.GetAsync(CancellationToken.None);

        // Act — добавляем непрочитанное БЕЗ события: кэш не должен обновиться
        _unread++;
        var second = await _handler.GetAsync(CancellationToken.None);

        // Assert
        first.Value.Should().Be(1);
        second.Value.Should().Be(1);
    }

    [Fact]
    public async Task FeedbackReadEvent_InvalidatesCache()
    {
        // Arrange
        _unread++;
        _unread++;
        (await _handler.GetAsync(CancellationToken.None)).Value.Should().Be(2);

        // Act — помечаем прочитанным и шлём событие (как FeedbackService.MarkRead)
        _unread--;
        _eventManager.TriggerEvent(new ManagerEventPayload(_eventManager.Defaults.FeedbackRead(), new { Id = Guid.NewGuid() }));

        // Assert
        (await _handler.GetAsync(CancellationToken.None)).Value.Should().Be(1);
    }

    [Fact]
    public async Task FeedbackAddEvent_InvalidatesCache()
    {
        // Arrange
        _unread++;
        (await _handler.GetAsync(CancellationToken.None)).Value.Should().Be(1);

        // Act
        _unread++;
        _eventManager.TriggerEvent(new ManagerEventPayload(_eventManager.Defaults.FeedbackAdd(), new { }));

        // Assert
        (await _handler.GetAsync(CancellationToken.None)).Value.Should().Be(2);
    }

    [Fact]
    public async Task FeedbackDeleteEvent_InvalidatesCache()
    {
        // Arrange
        _unread++;
        (await _handler.GetAsync(CancellationToken.None)).Value.Should().Be(1);

        // Act
        _unread--;
        _eventManager.TriggerEvent(new ManagerEventPayload(_eventManager.Defaults.FeedbackDelete(), new { Id = Guid.NewGuid() }));

        // Assert
        (await _handler.GetAsync(CancellationToken.None)).Value.Should().Be(0);
    }
}