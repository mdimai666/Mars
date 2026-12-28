using System.Globalization;
using System.Text.Json;
using Mars.Cms.Abstractions.Dto.Feedbacks;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.NavMenus;
using Mars.Cms.Abstractions.Dto.PostCategories;
using Mars.Cms.Abstractions.Dto.PostCategoryTypes;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Repositories.Helpers;
using Mars.Identity.Abstractions.Interfaces;
using Npgsql;

namespace Mars.Data.Repositories;

public sealed class CmsQueryRepository(NpgsqlDataSource source, IRequestContext request)
{
    public enum Result { List, First, Count, Any }

    public sealed record Filter(string Field, string Operation, object? Value);

    public sealed record Query(IReadOnlyList<Filter> Filters, string? Sort, bool Descending, int Skip, int Take, Result Result);

    private sealed record Source(string From, string Key, string Fields, bool IsMetadata = false);

    private static readonly Dictionary<Type, Source> _sources = new()
    {
        [typeof(PostQueryModel)] = new("cms.posts AS row", "Id",
            "Id CreatedAt ModifiedAt DeletedAt Slug Title Content Excerpt LangCode UserId PostTypeId StatusId Version"),
        [typeof(PostTypeDetail)] = new("cms.post_types AS row", "Id", "Id TypeName Title Disabled Visibility CreatedAt ModifiedAt"),
        [typeof(PostCategoryDetail)] = new("cms.post_categories AS row", "Id", "Id Slug Title CreatedAt ModifiedAt"),
        [typeof(PostCategoryTypeDetail)] = new("cms.post_category_types AS row", "Id", "Id TypeName Title CreatedAt ModifiedAt"),
        [typeof(NavMenuDetail)] = new("cms.nav_menus AS row", "Id", "Id Slug Title Disabled CreatedAt ModifiedAt"),
        [typeof(FeedbackDetail)] = new("cms.read_feedbacks($1::jsonb, NULL, NULL, NULL, false) AS row", "Id", "Id Title Content Email Phone IsRead CreatedAt ModifiedAt"),
        [typeof(PostStatusQueryModel)] = new("cms.post_statuses AS row", "Id", "Id PostTypeId Title Slug", true),
        [typeof(PostTypePresentationQueryModel)] = new("cms.post_type_presentations AS row", "PostTypeId", "PostTypeId", true),
        [typeof(PostFieldQueryModel)] = new("cms.meta_fields AS row", "Id", "Id PostTypeId Key Title", true),
        [typeof(NonPostFieldQueryModel)] = new("public.meta_fields AS row", "Id", "Id Key Title", true),
        [typeof(PostCategoryValueQueryModel)] = new("cms.post_category_meta_values AS row", "Id", "Id PostCategoryId MetaFieldId", true),
        [typeof(MetaSequenceQueryModel)] = new("(SELECT * FROM public.meta_sequences UNION ALL SELECT * FROM cms.meta_sequences) AS row",
            "Id", "Id MetaFieldId ScopeKey LastValue", true),
        [typeof(PostValueQueryModel)] = new("cms.posts AS post CROSS JOIN LATERAL cms.read_post_meta_values(ARRAY[post.id], NULL, true) AS row", "Id", "Id PostId MetaFieldId", true),
    };

    public static bool Supports(Type type) => _sources.ContainsKey(type);

    public async Task<object> ExecuteAsync(Type type, PostTypeDetail? postType, Query query, CancellationToken cancellationToken)
    {
        await using var command = BuildCommand(type, postType, query);
        if (query.Result is Result.Count or Result.Any)
            return (await command.ExecuteScalarAsync(cancellationToken))!;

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

        return await CmsSql.ReadAsync(command, row => row.GetGuid(0), cancellationToken);
    }

    internal NpgsqlCommand BuildCommand(Type type, PostTypeDetail? postType, Query query)
    {
        var definition = _sources[type];
        var arguments = new List<object?>();
        if (type == typeof(FeedbackDetail))
            arguments.Add(CmsUserContext.Serialize(request));
        var conditions = new List<string>();
        var joins = new Dictionary<string, (string Sql, string Column, Type Type)>();
        if (postType is not null)
            conditions.Add($"row.post_type_id = {Parameter(postType.Id)}");

        string Parameter(object? value)
        {
            arguments.Add(value);
            return "$" + arguments.Count;
        }

        (string Column, Type Type) Field(string name)
        {
            if (definition.Fields.Split(' ').Contains(name) && type.GetProperty(name) is { } property)
                return ("row." + JsonNamingPolicy.SnakeCaseLower.ConvertName(name), property.PropertyType);
            if (type == typeof(PostQueryModel) && name == "PostType.TypeName")
                return ("(SELECT type_name FROM cms.post_types WHERE id = row.post_type_id)", typeof(string));

            if (!joins.TryGetValue(name, out var join))
            {
                var field = postType?.MetaFields.FirstOrDefault(field => field.Key == name && !field.IsMultiple);
                var (column, valueType) = field?.Type switch
                {
                    MetaFieldType.Bool => ("\"bool\"", typeof(bool)),
                    MetaFieldType.Int => ("\"int\"", typeof(int)),
                    MetaFieldType.Long => ("\"long\"", typeof(long)),
                    MetaFieldType.Float => ("\"float\"", typeof(double)),
                    MetaFieldType.Decimal => ("\"decimal\"", typeof(decimal)),
                    MetaFieldType.DateTime => ("date_time", typeof(DateTime)),
                    MetaFieldType.String => ("string_short", typeof(string)),
                    MetaFieldType.Text => ("string_text", typeof(string)),
                    _ => throw new NotSupportedException($"QueryLang field '{name}' is unsupported for this CMS source."),
                };
                var alias = "meta" + joins.Count;
                join = ($"""
                    LEFT JOIN cms.read_post_scalar_values({Parameter(postType!.Id)}, ARRAY[{Parameter(field!.Id)}::uuid], NULL) AS {alias}
                        ON {alias}.post_id = row.id
                    """, $"{alias}.{column}", valueType);
                joins.Add(name, join);
            }
            return (join.Column, join.Type);
        }

        foreach (var filter in query.Filters)
        {
            var (column, valueType) = Field(filter.Field);
            var value = ConvertValue(filter.Value, valueType);
            conditions.Add((filter.Operation, value) switch
            {
                ("==", null) => $"{column} IS NULL",
                ("!=", null) => $"{column} IS NOT NULL",
                (_, null) => throw new NotSupportedException("QueryLang supports null only with == and !=."),
                ("Contains", string) when valueType == typeof(string) => $"strpos({column}, {Parameter(value)}) > 0",
                ("==", string) when type == typeof(PostQueryModel) && column == "row.slug"
                    => $"lower({column}) = lower({Parameter(value)})",
                ("!=", string) when type == typeof(PostQueryModel) && column == "row.slug"
                    => $"lower({column}) IS DISTINCT FROM lower({Parameter(value)})",
                ("==", _) => $"{column} = {Parameter(value)}",
                ("!=", _) => $"{column} IS DISTINCT FROM {Parameter(value)}",
                (">", _) => $"{column} > {Parameter(value)}",
                (">=", _) => $"{column} >= {Parameter(value)}",
                ("<", _) => $"{column} < {Parameter(value)}",
                ("<=", _) => $"{column} <= {Parameter(value)}",
                _ => throw new NotSupportedException($"QueryLang comparison '{filter.Operation}' is unsupported for '{filter.Field}'."),
            });
        }

        var key = Field(definition.Key).Column;
        var order = key;
        if (query.Sort is not null)
        {
            var column = Field(query.Sort).Column;
            order = column + (query.Descending ? " DESC NULLS LAST" : " ASC NULLS FIRST") + ", " + key;
        }
        var from = $"FROM {definition.From} {string.Join(" ", joins.Values.Select(join => join.Sql))}";
        if (conditions.Count > 0)
            from += " WHERE " + string.Join(" AND ", conditions);

        NpgsqlCommand Command(string sql) => source.CreateCommand(sql, arguments.ToArray());

        if (query.Result == Result.Count)
            return Command($"SELECT count(*)::integer {from}");
        if (query.Result == Result.Any)
            return Command($"SELECT EXISTS (SELECT 1 {from})");

        var page = $"ORDER BY {order} OFFSET {Parameter(query.Skip)} LIMIT {Parameter(query.Take)}";
        if (type == typeof(PostQueryModel))
            return Command($"""
                WITH page AS MATERIALIZED (SELECT ARRAY(SELECT {key} {from} {page}) AS ids)
                SELECT value::text FROM page
                CROSS JOIN LATERAL cms.read_posts_for_query(NULL, page.ids, {Parameter(postType is not null)}) AS value
                ORDER BY array_position(page.ids, (value->>'id')::uuid)
                """);
        if (type == typeof(PostTypeDetail))
            return Command($"""
                SELECT value::text FROM unnest(ARRAY(SELECT {key} {from} {page})) WITH ORDINALITY AS selected(id, ordinal)
                CROSS JOIN LATERAL cms.read_post_type_definitions(selected.id, NULL) AS value
                ORDER BY selected.ordinal
                """);
        if (type == typeof(PostValueQueryModel) || type == typeof(PostCategoryValueQueryModel))
        {
            var schema = type == typeof(PostValueQueryModel) ? "cms" : "public";
            return Command($"""
                SELECT (to_jsonb(row) || jsonb_build_object('meta_field',
                    (SELECT to_jsonb(field) FROM {schema}.meta_fields AS field
                     WHERE field.id = row.meta_field_id)))::text
                {from} {page}
                """);
        }
        return Command(definition.IsMetadata ? $"SELECT to_jsonb(row)::text {from} {page}" : $"SELECT {key} {from} {page}");
    }

    private static object? ConvertValue(object? value, Type fieldType)
    {
        if (value is null) return null;
        var type = Nullable.GetUnderlyingType(fieldType) ?? fieldType;
        if (type.IsInstanceOfType(value)) return value;
        return type == typeof(Guid) && value is string id ? Guid.Parse(id)
            : type == typeof(DateTimeOffset) && value is string instant ? DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture)
            : type == typeof(DateTime) && value is string date ? DateTime.Parse(date, CultureInfo.InvariantCulture)
            : type.IsEnum ? Convert.ToInt32(value, CultureInfo.InvariantCulture)
            : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
    }
}
