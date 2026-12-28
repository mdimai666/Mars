using FluentAssertions;
using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Core.Exceptions;
using Mars.Data.Repositories;
using Npgsql;

namespace Mars.Integration.Tests.PostgreSql;

public class FeedbackRepositoryTests : IClassFixture<CmsSqlFixture>, IAsyncLifetime
{
    private readonly NpgsqlDataSource _source;
    private readonly FeedbackRepository _repository;
    private readonly Guid _authorId;
    private readonly List<Guid> _ids = [];

    public FeedbackRepositoryTests(CmsSqlFixture fixture)
    {
        using var connection = fixture.CreateApplicationConnection();
        _source = NpgsqlDataSource.Create(connection.ConnectionString);
        _repository = new FeedbackRepository(_source);
        _authorId = fixture.AuthorId;
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _repository.DeleteMany(new() { Ids = _ids }, CancellationToken.None);
        _repository.Dispose();
        await _source.DisposeAsync();
    }

    private async Task<Guid> CreateFeedbackAsync(bool isRead = false)
    {
        var id = await _repository.Create(new()
        {
            Title = "Test feedback",
            Type = nameof(FeedbackType.InfoMessage),
            Phone = null,
            Email = null,
            FilledUsername = "Tester",
            Content = "Content",
            AuthorizedUserId = null,
        }, CancellationToken.None);
        _ids.Add(id);
        if (isRead)
            await _repository.MarkRead(id, CancellationToken.None);
        return id;
    }

    [Fact]
    public async Task Create_NewFeedback_IsReadFalseByDefault()
    {
        // Arrange
        var query = new CreateFeedbackQuery
        {
            Title = "New feedback",
            Phone = null,
            Email = "test@example.com",
            Type = FeedbackType.InfoMessage.ToString(),
            FilledUsername = "Tester",
            Content = "Content",
            AuthorizedUserId = null,
        };

        // Act
        var id = await _repository.Create(query, CancellationToken.None);
        _ids.Add(id);

        // Assert
        var entity = await _repository.GetDetail(id, CancellationToken.None);
        entity!.IsRead.Should().BeFalse();
    }

    [Fact]
    public async Task MarkRead_Unread_SetsIsReadAndReturnsTrue()
    {
        // Arrange
        var id = await CreateFeedbackAsync(isRead: false);

        // Act
        var changed = await _repository.MarkRead(id, CancellationToken.None);

        // Assert
        changed.Should().BeTrue();
        var entity = await _repository.GetDetail(id, CancellationToken.None);
        entity!.IsRead.Should().BeTrue();
        await using var command = _source.CreateCommand("SELECT modified_at FROM cms.read_feedbacks($1, NULL, NULL, false)");
        command.Parameters.AddWithValue(new[] { id });
        (await command.ExecuteScalarAsync()).Should().BeOfType<DateTime>();
    }

    [Fact]
    public async Task MarkRead_AlreadyRead_ReturnsFalse()
    {
        // Arrange
        var id = await CreateFeedbackAsync(isRead: true);

        // Act
        var changed = await _repository.MarkRead(id, CancellationToken.None);

        // Assert
        changed.Should().BeFalse();
    }

    [Fact]
    public async Task MarkRead_NotExist_ThrowsNotFoundException()
    {
        // Act
        var act = () => _repository.MarkRead(Guid.NewGuid(), CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task GetDetail_MapsIsRead()
    {
        // Arrange
        var id = await CreateFeedbackAsync(isRead: true);

        // Act
        var detail = await _repository.GetDetail(id, CancellationToken.None);

        // Assert
        detail!.IsRead.Should().BeTrue();
    }

    [Fact]
    public async Task GetDetail_AuthorizedAuthorWithMissingContactUsesAccountDetails()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var id = await _repository.Create(new()
        {
            Title = "Authorized feedback",
            Type = nameof(FeedbackType.Question),
            Phone = null,
            Email = null,
            FilledUsername = null!,
            Content = "",
            AuthorizedUserId = _authorId,
        }, cancellationToken);
        _ids.Add(id);

        var detail = await _repository.GetDetail(id, cancellationToken);
        detail!.IsAuthorizedUser.Should().BeTrue();
        detail.FilledUsername.Should().Be("Author Test");
        (await _repository.Get(id, cancellationToken))!.FilledUsername.Should().BeEmpty();
    }

    [Fact]
    public async Task List_IsReadFilter_ReturnsMatchingOnly()
    {
        // Arrange
        await CreateFeedbackAsync(isRead: false);
        await CreateFeedbackAsync(isRead: false);
        await CreateFeedbackAsync(isRead: true);

        // Act
        var unread = await _repository.List(new ListFeedbackQuery { IsRead = false }, CancellationToken.None);
        var read = await _repository.List(new ListFeedbackQuery { IsRead = true }, CancellationToken.None);
        var all = await _repository.List(new ListFeedbackQuery(), CancellationToken.None);

        // Assert
        unread.Items.Should().HaveCount(2);
        unread.Items.Should().OnlyContain(s => !s.IsRead);
        read.Items.Should().HaveCount(1);
        read.Items.Should().OnlyContain(s => s.IsRead);
        all.Items.Should().HaveCount(3);
        (await _repository.Count(false, null, CancellationToken.None)).Should().Be(2);
        (await _repository.Count(null, DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None)).Should().Be(0);
    }

    [Fact]
    public async Task ListTable_IsReadFilter_ReturnsMatchingOnly()
    {
        // Arrange
        await CreateFeedbackAsync(isRead: false);
        await CreateFeedbackAsync(isRead: true);

        // Act
        var unread = await _repository.ListTable(new ListFeedbackQuery { IsRead = false }, CancellationToken.None);

        // Assert
        unread.Items.Should().HaveCount(1);
        unread.Items.Should().OnlyContain(s => !s.IsRead);
    }
}
