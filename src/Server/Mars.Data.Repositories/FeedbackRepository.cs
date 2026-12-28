using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Repositories;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Data.Repositories.Helpers;
using Mars.Identity.Abstractions.Interfaces;
using Npgsql;

namespace Mars.Data.Repositories;

internal sealed class FeedbackRepository(NpgsqlDataSource source, IRequestContext request) : IFeedbackRepository
{
    private const string Columns = """
        id, created_at, title, feedback_type, content, coalesce(email, author_email), coalesce(phone, author_phone),
        coalesce(filled_username, author_name, ''), authorized_user_id IS NOT NULL, is_read
        """;
    private bool _disposed;

    public async Task<FeedbackSummary?> Get(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], false, MapSummary, cancellationToken)).SingleOrDefault();

    public async Task<FeedbackDetail?> GetDetail(Guid id, CancellationToken cancellationToken)
        => (await ReadAsync([id], true, MapDetail, cancellationToken)).SingleOrDefault();

    public async Task<FeedbackDetail> Create(CreateFeedbackQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        var kind = (int)Enum.Parse<FeedbackType>(query.Type);
        await using var command = source.CreateCommand("""
            SELECT id, created_at, title, feedback_type, content, email, phone, filled_username, is_authorized_user, is_read
            FROM cms.create_feedback($1::jsonb, $2, $3, $4, $5, $6::text, $7::text, $8::text)
            """, CmsUserContext.Serialize(request), Guid.CreateVersion7(), query.Title, kind, query.Content, query.Email,
            query.Phone, query.FilledUsername);
        return (await CmsSql.ReadAsync(command, MapDetail, cancellationToken)).Single();
    }

    public async Task Update(UpdateFeedbackQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);
        var kind = (int)Enum.Parse<FeedbackType>(query.Type);
        if (!await source.ScalarAsync<bool>("SELECT cms.update_feedback_type($1::jsonb, $2, $3)", cancellationToken,
            CmsUserContext.Serialize(request), query.Id, kind))
            throw new NotFoundException();
    }

    public async Task<bool> MarkRead(Guid id, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return await source.ScalarAsync<bool?>("SELECT cms.mark_feedback_read($1::jsonb, $2)", cancellationToken,
            CmsUserContext.Serialize(request), id)
            ?? throw new NotFoundException();
    }

    public async Task Delete(Guid id, CancellationToken cancellationToken)
    {
        if (await DeleteFeedbacksAsync([id], cancellationToken) == 0)
            throw new NotFoundException();
    }

    public Task<int> DeleteMany(DeleteManyFeedbackQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        return DeleteFeedbacksAsync(query.Ids.ToArray(), cancellationToken);
    }

    private Task<int> DeleteFeedbacksAsync(Guid[] ids, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<int>("SELECT cms.delete_feedbacks($1::jsonb, $2)", cancellationToken,
            CmsUserContext.Serialize(request), ids);
    }

    public Task<int> Count(bool? isRead, DateTimeOffset? createdSince, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return source.ScalarAsync<int>("SELECT cms.count_feedbacks($1::jsonb, $2::boolean, $3::timestamptz)", cancellationToken,
            CmsUserContext.Serialize(request), isRead, createdSince?.ToUniversalTime());
    }

    public void Dispose() => _disposed = true;

    public async Task<IReadOnlyCollection<FeedbackSummary>> ListAll(ListAllFeedbackQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), false, MapSummary, cancellationToken);

    public async Task<IReadOnlyCollection<FeedbackDetail>> ListAllDetail(ListAllFeedbackQuery query, CancellationToken cancellationToken)
        => await ReadAsync(query.Ids?.ToArray(), true, MapDetail, cancellationToken);

    private async Task<T[]> ReadAsync<T>(Guid[]? ids, bool includeAuthor, Func<NpgsqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await using var command = source.CreateCommand($"""
            SELECT {Columns} FROM cms.read_feedbacks($1::jsonb, $2::uuid[], NULL, NULL, $3)
            ORDER BY created_at DESC, id
            """, CmsUserContext.Serialize(request), ids, includeAuthor);
        return await CmsSql.ReadAsync(command, map, cancellationToken);
    }

    public async Task<ListDataResult<FeedbackSummary>> List(ListFeedbackQuery query, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(query);

        var order = CmsSql.Sort(query.Sort, key => key switch
        {
            "CreatedAt" => "created_at",
            "ModifiedAt" => "modified_at",
            "Title" => "title",
            "FeedbackType" => "feedback_type",
            "Content" => "content",
            "Email" => "feedback.email",
            "Phone" => "feedback.phone",
            "FilledUsername" => "feedback.filled_username",
            "IsRead" => "is_read",
            "AuthorizedUserId" => "authorized_user_id",
            _ => "id",
        });
        var total = query.IncludeTotalCount ? ", count(*) OVER ()::integer" : "";
        await using var command = source.CreateCommand($"""
            SELECT {Columns}{total}
            FROM cms.read_feedbacks($1::jsonb, NULL, $2::boolean, $3::text, false) AS feedback
            ORDER BY {order}
            OFFSET $4 LIMIT $5
            """, CmsUserContext.Serialize(request), query.IsRead, CmsSql.SearchPattern(query.Search), Math.Max(0, query.Skip), Math.Max(0L, (long)query.Take + 1));
        return await CmsSql.ReadPageAsync(command, query, MapSummary, cancellationToken);
    }

    public async Task<PagingResult<FeedbackSummary>> ListTable(ListFeedbackQuery query, CancellationToken cancellationToken)
    {
        var result = await List(query, cancellationToken);
        return result.Items.Count == 0 && !result.HasMoreData
            ? PagingResult<FeedbackSummary>.Empty()
            : new(result.Items, query, result.HasMoreData, result.TotalCount);
    }

    private static FeedbackSummary MapSummary(NpgsqlDataReader row) => new()
    {
        Id = row.GetGuid(0),
        CreatedAt = row.GetFieldValue<DateTimeOffset>(1),
        Title = row.GetString(2),
        Type = ((FeedbackType)row.GetInt32(3)).ToString(),
        Excerpt = row.ReadNullableString(4)?.TextEllipsis(150) ?? "",
        Email = row.ReadNullableString(5),
        Phone = row.ReadNullableString(6),
        FilledUsername = row.GetString(7),
        IsAuthorizedUser = row.GetBoolean(8),
        IsRead = row.GetBoolean(9),
    };

    private static FeedbackDetail MapDetail(NpgsqlDataReader row) => new()
    {
        Id = row.GetGuid(0),
        CreatedAt = row.GetFieldValue<DateTimeOffset>(1),
        Title = row.GetString(2),
        Type = ((FeedbackType)row.GetInt32(3)).ToString(),
        Content = row.ReadNullableString(4) ?? "",
        Email = row.ReadNullableString(5),
        Phone = row.ReadNullableString(6),
        FilledUsername = row.GetString(7),
        IsAuthorizedUser = row.GetBoolean(8),
        IsRead = row.GetBoolean(9),
    };
}
