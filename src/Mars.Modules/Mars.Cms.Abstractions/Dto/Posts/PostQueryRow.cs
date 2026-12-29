using System.Collections;
using System.Dynamic;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.MetaFields;
using Mars.Core.Interfaces;

namespace Mars.Cms.Abstractions.Dto.Posts;

[JsonConverter(typeof(PostQueryRowJsonConverter))]
public sealed class PostQueryRow : DynamicObject, IReadOnlyDictionary<string, object?>, IDictionary<string, object?>, IHasId
{
    private readonly Dictionary<string, object?> _postMembers;
    private readonly Dictionary<string, object?> _fields = new(StringComparer.Ordinal);

    public PostQueryRow(PostQueryModel post, PostTypeDetail postType)
    {
        Post = post;
        var values = post.MetaValues.ToLookup(value => value.MetaField.Id);
        foreach (var field in postType.MetaFields)
        {
            var fieldValues = values[field.Id];
            var first = fieldValues.FirstOrDefault();

            if (field.IsTypeRelation)
                _fields.TryAdd(field.Key, null);
            else if (field.Type != MetaFieldType.Query)
            {
                _fields.TryAdd(field.Key, field.Type switch
                {
                    MetaFieldType.Select => field.Variants?.FirstOrDefault(variant => variant.Id == first?.VariantId),
                    MetaFieldType.SelectMany => fieldValues.SelectMany(value =>
                        field.Variants?.Where(variant => value.VariantsIds.Contains(variant.Id)) ?? []).ToArray(),
                    _ => first?.GetValueSimple(field.Type),
                });
            }
        }
        foreach (var relation in postType.MetaFields.Where(field => field.IsTypeRelation))
            _fields.TryAdd(relation.Key + "Id", values[relation.Id].FirstOrDefault()?.ModelId);

        _postMembers = new(StringComparer.Ordinal)
        {
            [nameof(post.Id)] = post.Id,
            [nameof(post.Version)] = post.Version,
            [nameof(post.CreatedAt)] = post.CreatedAt,
            [nameof(post.ModifiedAt)] = post.ModifiedAt,
            [nameof(post.DeletedAt)] = post.DeletedAt,
            [nameof(post.Slug)] = post.Slug,
            [nameof(post.Title)] = post.Title,
            [nameof(post.Tags)] = post.Tags,
            [nameof(post.Content)] = post.Content,
            [nameof(post.Excerpt)] = post.Excerpt,
            [nameof(post.LangCode)] = post.LangCode,
            [nameof(post.UserId)] = post.UserId,
            [nameof(post.User)] = post.User,
            [nameof(post.PostTypeId)] = post.PostTypeId,
            [nameof(post.PostType)] = post.PostType,
            [nameof(post.StatusId)] = post.StatusId,
            [nameof(post.PostStatus)] = post.PostStatus,
            [nameof(post.MetaValues)] = Array.Empty<MetaValueDetailDto>(),
            [nameof(post.Categories)] = post.Categories,
        };
    }

    public PostQueryModel Post { get; }
    public IReadOnlyDictionary<string, object?> Fields => _fields;
    Guid IHasId.Id => Post.Id;

    public object? this[string key] => _postMembers.TryGetValue(key, out var value) ? value : _fields[key];

    IEnumerable<string> IReadOnlyDictionary<string, object?>.Keys => this.Select(entry => entry.Key);
    IEnumerable<object?> IReadOnlyDictionary<string, object?>.Values => this.Select(entry => entry.Value);
    int IReadOnlyCollection<KeyValuePair<string, object?>>.Count => _postMembers.Count + _fields.Keys.Except(_postMembers.Keys).Count();

    // Scriban recognizes IDictionary and reads the same exact keys as Handlebars.
    object? IDictionary<string, object?>.this[string key] { get => this[key]; set => throw new NotSupportedException(); }
    ICollection<string> IDictionary<string, object?>.Keys => ((IReadOnlyDictionary<string, object?>)this).Keys.ToArray();
    ICollection<object?> IDictionary<string, object?>.Values => ((IReadOnlyDictionary<string, object?>)this).Values.ToArray();
    int ICollection<KeyValuePair<string, object?>>.Count => ((IReadOnlyCollection<KeyValuePair<string, object?>>)this).Count;
    bool ICollection<KeyValuePair<string, object?>>.IsReadOnly => true;
    void IDictionary<string, object?>.Add(string key, object? value) => throw new NotSupportedException();
    bool IDictionary<string, object?>.Remove(string key) => throw new NotSupportedException();
    void ICollection<KeyValuePair<string, object?>>.Add(KeyValuePair<string, object?> item) => throw new NotSupportedException();
    bool ICollection<KeyValuePair<string, object?>>.Remove(KeyValuePair<string, object?> item) => throw new NotSupportedException();
    void ICollection<KeyValuePair<string, object?>>.Clear() => throw new NotSupportedException();
    bool ICollection<KeyValuePair<string, object?>>.Contains(KeyValuePair<string, object?> item)
        => TryGetValue(item.Key, out var value) && EqualityComparer<object?>.Default.Equals(value, item.Value);
    void ICollection<KeyValuePair<string, object?>>.CopyTo(KeyValuePair<string, object?>[] array, int arrayIndex)
        => EnumerateMembers().ToArray().CopyTo(array, arrayIndex);

    public bool ContainsKey(string key) => _postMembers.ContainsKey(key) || _fields.ContainsKey(key);
    public bool TryGetValue(string key, out object? value) =>
        _postMembers.TryGetValue(key, out value) || _fields.TryGetValue(key, out value);

    public override bool TryGetMember(GetMemberBinder binder, out object? result) => TryGetValue(binder.Name, out result);

    public void SetRelation(string key, object target) => _fields[key] = target;

    private IEnumerable<KeyValuePair<string, object?>> EnumerateMembers() =>
        _postMembers.Concat(_fields.Where(field => !_postMembers.ContainsKey(field.Key)));

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => EnumerateMembers().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal IReadOnlyDictionary<string, object?> PostMembers => _postMembers;
}

internal sealed class PostQueryRowJsonConverter : JsonConverter<PostQueryRow>
{
    public override PostQueryRow Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, PostQueryRow value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        var baseNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, member) in value.PostMembers)
        {
            var name = options.PropertyNamingPolicy?.ConvertName(key) ?? key;
            baseNames.Add(name);
            writer.WritePropertyName(name);
            JsonSerializer.Serialize(writer, member, options);
        }
        foreach (var (key, field) in value.Fields)
        {
            if (baseNames.Contains(key))
                continue;

            writer.WritePropertyName(key);
            JsonSerializer.Serialize(writer, field, options);
        }
        writer.WriteEndObject();
    }
}
