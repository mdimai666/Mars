using System.Text.Json;
using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.PostCategoryTypes;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Data.Repositories.Helpers;
using Npgsql;

namespace Mars.Data.Repositories;

public sealed class CmsQueryRepository(NpgsqlDataSource source, CmsUserContext context)
{
    public enum Result { List, First, Count, Any }

    public sealed record Filter(string Field, string Operation, object? Value);

    public sealed record Query(IReadOnlyList<Filter> Filters, string? Sort, bool Descending, int Skip, int Take, Result Result);

    private sealed record Source(string Key, bool IsMetadata = false);

    private static readonly Dictionary<Type, Source> _sources = new()
    {
        [typeof(PostQueryModel)] = new("post"),
        [typeof(PostTypeDetail)] = new("post_type"),
        [typeof(PostCategoryDetail)] = new("post_category"),
        [typeof(PostCategoryTypeDetail)] = new("post_category_type"),
        [typeof(NavMenuDetail)] = new("nav_menu"),
        [typeof(FeedbackDetail)] = new("feedback"),
        [typeof(PostStatusQueryModel)] = new("post_status", true),
        [typeof(PostTypePresentationQueryModel)] = new("post_type_presentation", true),
        [typeof(PostFieldQueryModel)] = new("post_field", true),
        [typeof(NonPostFieldQueryModel)] = new("non_post_field", true),
        [typeof(PostCategoryValueQueryModel)] = new("post_category_value", true),
        [typeof(MetaSequenceQueryModel)] = new("meta_sequence", true),
        [typeof(PostValueQueryModel)] = new("post_value", true),
    };

    public static bool Supports(Type type) => _sources.ContainsKey(type);

    public async Task<object> ExecuteAsync(Type type, PostTypeDetail? postType, Query query, CancellationToken cancellationToken)
    {
        await using var command = BuildCommand(type, postType, query);
        try
        {
            return await ReadResult(type, query.Result, command, cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.FeatureNotSupported)
        {
            throw new NotSupportedException(exception.MessageText, exception);
        }
    }

    private static async Task<object> ReadResult(Type type, Result result, NpgsqlCommand command, CancellationToken cancellationToken)
    {
        if (result == Result.Count)
            return JsonSerializer.Deserialize<int>((string)(await command.ExecuteScalarAsync(cancellationToken))!);
        if (result == Result.Any)
            return JsonSerializer.Deserialize<bool>((string)(await command.ExecuteScalarAsync(cancellationToken))!);

        if (type == typeof(PostQueryModel))
            return await CmsSql.ReadAsync(command, row =>
                JsonSerializer.Deserialize<PostQueryModel>(row.GetString(0), CmsMetaJson.Options)!, cancellationToken);
        if (type == typeof(PostTypeDetail))
            return await CmsSql.ReadAsync(command, row => PostTypeDefinitions.ReadDetail(row.GetString(0)), cancellationToken);
        if (_sources[type].IsMetadata)
        {
            var rows = await CmsSql.ReadAsync(command, row =>
                JsonSerializer.Deserialize(row.GetString(0), type, CmsMetaJson.Options)!, cancellationToken);
            var typedRows = Array.CreateInstance(type, rows.Length);
            rows.CopyTo(typedRows, 0);
            return typedRows;
        }

        return await CmsSql.ReadAsync(command, row => JsonSerializer.Deserialize<Guid>(row.GetString(0)), cancellationToken);
    }

    internal NpgsqlCommand BuildCommand(Type type, PostTypeDetail? postType, Query query)
        => source.CreateCommand(
            "SELECT value::text FROM cms.query_content($1::jsonb, $2, $3::uuid, $4::jsonb) AS value",
            context.Serialize(), _sources[type].Key, postType?.Id,
            JsonSerializer.Serialize(new
            {
                filters = query.Filters.Select(filter => new { field = filter.Field, op = filter.Operation, value = filter.Value }),
                sort = query.Sort,
                descending = query.Descending,
                skip = query.Skip,
                take = query.Take,
                result = query.Result.ToString(),
            }));
}
