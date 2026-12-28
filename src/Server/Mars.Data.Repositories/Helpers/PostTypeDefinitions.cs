using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Utils;
using Mars.Cms.Contracts.PostTypes;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Forms.Contracts;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostTypeDefinitions
{
    private static readonly JsonSerializerOptions _sqlJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    internal static JsonSerializerOptions OwnedJson { get; } = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    internal static async Task<IReadOnlyCollection<PostTypeDetail>> ReadAsync(
        NpgsqlDataSource source, string actor, Guid? id, string? name, CancellationToken cancellationToken)
    {
        await using var command = source.CreateCommand("""
            SELECT definition::text FROM cms.read_post_type_definitions($1::jsonb, $2::uuid, $3::text) AS definition
            """, actor, id, name);
        return await CmsSql.ReadAsync(command, row => ReadDetail(row.GetString(0)), cancellationToken);
    }

    internal static async Task<Guid> SaveAsync(NpgsqlDataSource source, string actor, Guid id, string typeName, string title,
        IReadOnlyCollection<string> tags, IReadOnlyCollection<string> enabledFeatures, bool disabled, PostTypeVisibility visibility,
        string? imageFieldKey, IReadOnlyCollection<MetaFieldDto> fields, IReadOnlyCollection<PostStatusDto> statuses,
        IReadOnlyCollection<FormFieldSettings>? systemFields, uint? expectedVersion, bool create, CancellationToken cancellationToken)
    {
        var definition = new JsonObject
        {
            ["type_name"] = typeName,
            ["title"] = title,
            ["tags"] = JsonSerializer.SerializeToNode(tags),
            ["enabled_features"] = JsonSerializer.SerializeToNode(enabledFeatures),
            ["disabled"] = disabled,
            ["visibility"] = (int)visibility,
            ["image_field_key"] = imageFieldKey,
            ["fields"] = WriteFields(fields),
            ["statuses"] = JsonSerializer.SerializeToNode(statuses.Select(status => new
            {
                Id = status.Id == Guid.Empty ? Guid.CreateVersion7() : status.Id,
                status.Slug,
                status.Title,
                status.Color,
                status.Order,
            }), _sqlJson),
        };
        if (create || systemFields is not null) definition["options"] = ((JsonNode?)null).WithSystemFields(systemFields);
        var json = definition.ToJsonString();
        var version = expectedVersion?.ToString(CultureInfo.InvariantCulture);

        try
        {
            return await source.ScalarAsync<Guid>("SELECT cms.save_post_type_definition($1::jsonb, $2, $3::xid, $4::jsonb, $5)",
                cancellationToken, actor, id, version, json, create);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_post_type_edit_version")
        {
            throw new ExpiredVersionTokenException("VersionToken Expired", error);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_post_type_not_found")
        {
            throw new NotFoundException();
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_post_type_definition")
        {
            throw MarsValidationException.FromSingleError("MetaFields", error.MessageText);
        }
        catch (PostgresException error) when (error.ConstraintName == "uq_post_types_type_name")
        {
            throw MarsValidationException.FromSingleError("TypeName", error.MessageText);
        }
        catch (PostgresException error) when (PostStorageErrors.Map(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task<int> DeleteAsync(NpgsqlDataSource source, string actor, IReadOnlyDictionary<Guid, uint> versions, CancellationToken cancellationToken)
    {
        var entries = versions.ToArray();
        var ids = entries.Select(entry => entry.Key).ToArray();
        var expectedVersions = entries.Select(entry => entry.Value.ToString(CultureInfo.InvariantCulture)).ToArray();
        try
        {
            return await source.ScalarAsync<int>("SELECT cms.delete_post_type_definitions($1::jsonb, $2, $3::xid[])",
                cancellationToken, actor, ids, expectedVersions);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_post_type_edit_version")
        {
            throw new ExpiredVersionTokenException("VersionToken Expired", error);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_internal_post_type")
        {
            throw MarsValidationException.FromSingleError("TypeName", error.MessageText);
        }
        catch (PostgresException error) when (PostStorageErrors.Map(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static JsonArray WriteFields(IReadOnlyCollection<MetaFieldDto> fields)
    {
        var result = new JsonArray();
        foreach (var field in fields)
        {
            var variants = field.Variants ?? [];
            var keys = MetaFieldKeyNormalizer.NormalizeUniqueVariantKeys(variants.Select(variant => (variant.Id, variant.Key, variant.Title)));
            result.Add(JsonSerializer.SerializeToNode(new
            {
                Id = field.Id == Guid.Empty ? Guid.CreateVersion7() : field.Id,
                Key = MetaFieldKeyNormalizer.Normalize(field.Key),
                field.Title,
                field.Description,
                field.Type,
                field.Tags,
                field.Order,
                ModelName = field.ModelName.AsNullIfEmpty(),
                field.MinValue,
                field.MaxValue,
                field.Hidden,
                field.Disabled,
                field.IsNullable,
                field.IsMultiple,
                Variants = JsonSerializer.SerializeToNode(variants.Zip(keys, (variant, key) => variant with { Key = key }), OwnedJson),
                Default = JsonSerializer.SerializeToNode(field.Default, OwnedJson),
                field.Options,
            }, _sqlJson));
        }
        return result;
    }

    internal static PostTypeDetail ReadDetail(string json)
    {
        var definition = JsonNode.Parse(json)!;
        var payload = definition["type"]!;
        var type = payload.Deserialize<PostTypeSummary>(CmsMetaJson.Options)!;
        var presentation = definition["presentation"];
        return new()
        {
            Id = type.Id,
            Version = type.Version,
            CreatedAt = type.CreatedAt,
            ModifiedAt = payload["modified_at"]?.GetValue<DateTimeOffset>(),
            TypeName = type.TypeName,
            Title = type.Title,
            Tags = type.Tags,
            EnabledFeatures = type.EnabledFeatures,
            Disabled = type.Disabled,
            Visibility = type.Visibility,
            ImageFieldKey = type.ImageFieldKey,
            PostStatusList = definition["statuses"].Deserialize<PostStatusDto[]>(CmsMetaJson.Options)!,
            MetaFields = definition["fields"].Deserialize<MetaFieldDto[]>(CmsMetaJson.Options)!,
            Presentation = new()
            {
                ListViewTemplate = presentation?["list_view_template_source_uri"]?.GetValue<string>(),
                Grid = PostTypeGridSettingsJson.Parse(presentation?["grid_settings"]),
            },
            Form = payload["options"].GetFormLayout(),
            SystemFields = payload["options"].GetSystemFields(),
        };
    }
}
