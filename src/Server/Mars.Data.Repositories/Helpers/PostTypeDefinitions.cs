using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.PostTypes;
using Mars.Core.Exceptions;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.OwnedTypes.MetaFields;
using Mars.Data.Repositories.Mappings;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Data.Repositories.Helpers;

internal static class PostTypeDefinitions
{
    private static readonly JsonSerializerOptions _sqlJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static readonly JsonSerializerOptions _ownedJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    internal static async Task<IReadOnlyCollection<PostTypeDetail>> ReadAsync(
        MarsDbContext db, Guid? id, string? name, CancellationToken cancellationToken)
    {
        var definitions = await db.Database.SqlQuery<string>($"""
            SELECT definition::text AS "Value"
            FROM cms.read_post_type_definitions({id}::uuid, {name}::text) AS definition
            """).ToListAsync(cancellationToken);
        return definitions.Select(ReadDetail).ToArray();
    }

    internal static async Task<Guid> SaveAsync(MarsDbContext db, PostTypeEntity type, uint? expectedVersion,
        bool create, bool saveOptions, CancellationToken cancellationToken)
    {
        RequirePostgreSql(db);
        var id = type.Id == Guid.Empty && create ? Guid.CreateVersion7() : type.Id;
        var fields = new JsonArray();
        foreach (var field in type.MetaFields!)
        {
            MetaFieldsTools.EnsureVariantKeys(field.Variants);
            fields.Add(JsonSerializer.SerializeToNode(new
            {
                field.Id,
                field.Key,
                field.Title,
                field.Description,
                field.Type,
                field.Tags,
                field.Order,
                field.ModelName,
                field.MinValue,
                field.MaxValue,
                field.Hidden,
                field.Disabled,
                field.IsNullable,
                field.IsMultiple,
                Variants = JsonSerializer.SerializeToNode(field.Variants, _ownedJson),
                Default = JsonSerializer.SerializeToNode(field.Default, _ownedJson),
                field.Options,
            }, _sqlJson));
        }

        var definition = new JsonObject
        {
            ["type_name"] = type.TypeName,
            ["title"] = type.Title,
            ["tags"] = JsonSerializer.SerializeToNode(type.Tags),
            ["enabled_features"] = JsonSerializer.SerializeToNode(type.EnabledFeatures),
            ["disabled"] = type.Disabled,
            ["visibility"] = (int)type.Visibility,
            ["image_field_key"] = type.ImageFieldKey,
            ["fields"] = fields,
            ["statuses"] = JsonSerializer.SerializeToNode(type.Statuses!.Select(status => new
            {
                status.Id,
                status.Slug,
                status.Title,
                status.Color,
                status.Order,
            }), _sqlJson),
        };
        if (saveOptions) definition["options"] = type.Options;
        var json = definition.ToJsonString();
        var version = expectedVersion?.ToString(CultureInfo.InvariantCulture);

        try
        {
            return await db.Database.SqlQuery<Guid>($"""
                SELECT cms.save_post_type_definition({id}, {version}::xid, {json}::jsonb, {create}) AS "Value"
                """).SingleAsync(cancellationToken);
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
        catch (PostgresException error) when (PostScalarStorage.ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    internal static async Task<int> DeleteAsync(MarsDbContext db, IReadOnlyDictionary<Guid, uint> versions, CancellationToken cancellationToken)
    {
        RequirePostgreSql(db);
        var entries = versions.ToArray();
        var ids = entries.Select(entry => entry.Key).ToArray();
        var expectedVersions = entries.Select(entry => entry.Value.ToString(CultureInfo.InvariantCulture)).ToArray();
        try
        {
            return await db.Database.SqlQuery<int>($"""
                SELECT cms.delete_post_type_definitions({ids}, {expectedVersions}::xid[]) AS "Value"
                """).SingleAsync(cancellationToken);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_post_type_edit_version")
        {
            throw new ExpiredVersionTokenException("VersionToken Expired", error);
        }
        catch (PostgresException error) when (error.ConstraintName == "cms_internal_post_type")
        {
            throw MarsValidationException.FromSingleError("TypeName", error.MessageText);
        }
        catch (PostgresException error) when (PostScalarStorage.ValidationError(error) is { } validation)
        {
            throw validation;
        }
    }

    private static void RequirePostgreSql(MarsDbContext db)
    {
        if (!db.Database.IsNpgsql())
            throw new NotSupportedException("Editing the CMS post type catalog requires PostgreSQL.");
    }

    private static PostTypeDetail ReadDetail(string json)
    {
        var definition = JsonNode.Parse(json)!;
        var type = definition["type"].Deserialize<PostTypeEntity>(_sqlJson)!;
        type.Statuses = definition["statuses"].Deserialize<List<PostStatusEntity>>(_sqlJson)!;
        type.Presentation = definition["presentation"]?.Deserialize<PostTypePresentationEntity>(_sqlJson);
        type.MetaFields = definition["fields"]!.AsArray().Select(field =>
        {
            var entity = field.Deserialize<MetaFieldEntity>(_sqlJson)!;
            entity.Variants = field!["variants"]?.Deserialize<List<MetaFieldVariant>>() ?? [];
            entity.Default = field["default"]?.Deserialize<MetaFieldDefaultValue>(_ownedJson);
            return entity;
        }).ToList();
        return type.ToDetail();
    }
}
