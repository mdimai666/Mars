using System.Globalization;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Data.Contexts;
using Mars.Data.Entities;
using Mars.Data.Repositories.Helpers;
using Mars.Options.Abstractions.Services;
using Microsoft.EntityFrameworkCore;

namespace Mars.Cms.Host.Services;

internal class PostMetaColumnsService : IPostMetaColumnsService
{
    private readonly MarsDbContext _marsDbContext;
    private readonly IMetaModelTypesLocator _metaModelTypesLocator;
    private readonly IServiceProvider _serviceProvider;
    private readonly IOptionService _optionService;

    public PostMetaColumnsService(MarsDbContext marsDbContext,
                                  IMetaModelTypesLocator metaModelTypesLocator,
                                  IServiceProvider serviceProvider,
                                  IOptionService optionService)
    {
        _marsDbContext = marsDbContext;
        _metaModelTypesLocator = metaModelTypesLocator;
        _serviceProvider = serviceProvider;
        _optionService = optionService;
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string?>>> GetDisplayValuesAsync(
        string typeName,
        IReadOnlyCollection<string> fieldKeys,
        IReadOnlyCollection<Guid> postIds,
        CancellationToken cancellationToken = default)
    {
        var empty = new Dictionary<Guid, IReadOnlyDictionary<string, string?>>();
        if (postIds.Count == 0 || fieldKeys.Count == 0) return empty;

        var postType = _metaModelTypesLocator.GetPostTypeByName(typeName);
        if (postType is null) return empty;

        var fields = postType.MetaFields
                             .Where(f => fieldKeys.Contains(f.Key) && f.Type != MetaFieldType.Query)
                             .ToList();
        if (fields.Count == 0) return empty;

        var scalarFields = _marsDbContext.Database.IsNpgsql()
            ? fields.Where(f => PostTypeGridConstants.UsesScalarStorage(f.Type, f.IsNullable, f.IsMultiple))
                .Select(f => f.Id).ToHashSet()
            : [];
        if (_marsDbContext.Database.IsNpgsql())
        {
            var required = await PostScalarStorage.RequiredFieldIdsAsync(_marsDbContext,
                fields.Where(f => PostScalarStorage.CanMapRequired(f.Type, f.IsNullable, f.IsMultiple))
                    .Select(f => f.Id).ToArray(), cancellationToken);
            scalarFields.UnionWith(required);
        }
        var scalarValues = scalarFields.Count == 0
            ? new Dictionary<(Guid, Guid), PostScalarStorage>()
            : await PostScalarStorage.Query(_marsDbContext, postType.Id, scalarFields.ToArray(), postIds.ToArray())
                .ToDictionaryAsync(v => (v.PostId, v.FieldId), cancellationToken);

        if (_marsDbContext.Database.IsNpgsql())
        {
            var listIds = fields.Where(f => PostScalarStorage.IsListMapped(f.Type, f.IsMultiple))
                .Select(f => f.Id).ToArray();
            if (listIds.Length != 0)
            {
                var items = await PostScalarStorage.QueryList(_marsDbContext, postType.Id, listIds, postIds.ToArray())
                    .OrderBy(v => v.Index).ThenBy(v => v.ValueId).ToListAsync(cancellationToken);
                // The grid contract displays the first scalar item, including an empty first item.
                foreach (var item in items)
                    scalarValues.TryAdd((item.PostId, item.FieldId), item);
                scalarFields.UnionWith(listIds);
            }
        }

        var choiceFields = _marsDbContext.Database.IsNpgsql()
            ? fields.Where(f => PostChoiceStorage.IsMapped(f.Type)).Select(f => f.Id).ToHashSet()
            : [];
        var choices = new Dictionary<(Guid, Guid), PostChoiceStorage>();
        if (choiceFields.Count != 0)
        {
            var items = await PostChoiceStorage.Query(_marsDbContext, postType.Id, choiceFields.ToArray(), postIds.ToArray())
                .OrderBy(value => value.Index).ThenBy(value => value.ValueId).ToListAsync(cancellationToken);
            foreach (var item in items)
                choices.TryAdd((item.PostId, item.FieldId), item);
        }

        var fieldIds = fields.Select(f => f.Id).Where(id => !scalarFields.Contains(id) && !choiceFields.Contains(id)).ToList();
        var values = fieldIds.Count == 0 ? [] : await _marsDbContext.PostMetaValues.AsNoTracking()
                                         .Where(v => postIds.Contains(v.PostId) && fieldIds.Contains(v.MetaFieldId))
                                         .OrderBy(v => v.Index).ThenBy(v => v.Id)
                                         .ToListAsync(cancellationToken);

        if (_marsDbContext.Database.IsNpgsql())
        {
            var referenceIds = fields.Where(field => PostReferenceStorage.IsMapped(field.Type, field.ModelName))
                .Select(field => field.Id).ToHashSet();
            if (referenceIds.Count != 0)
            {
                var references = await PostReferenceStorage.Query(_marsDbContext, postType.Id,
                        referenceIds.ToArray(), postIds.ToArray())
                    .ToDictionaryAsync(value => value.ValueId, value => value.TargetId, cancellationToken);
                foreach (var value in values.Where(value => referenceIds.Contains(value.MetaFieldId)))
                    value.ModelId = references.TryGetValue(value.Id, out var targetId) ? targetId : null;
            }
        }

        var relationTitles = await LoadRelationTitlesAsync(fields, values, cancellationToken);
        var filePreviews = await LoadFilePreviewsAsync(fields, values, cancellationToken);
        var byPostAndField = values.ToLookup(v => (v.PostId, v.MetaFieldId));

        var result = new Dictionary<Guid, IReadOnlyDictionary<string, string?>>();
        foreach (var postId in postIds)
        {
            var row = new Dictionary<string, string?>();
            foreach (var field in fields)
            {
                if (scalarFields.Contains(field.Id))
                {
                    row[field.Key] = FormatScalar(scalarValues.GetValueOrDefault((postId, field.Id)));
                    continue;
                }
                if (choiceFields.Contains(field.Id))
                {
                    var choice = choices.GetValueOrDefault((postId, field.Id));
                    row[field.Key] = choice is null ? null : FormatChoice(field, choice.VariantId, choice.VariantsIds);
                    continue;
                }
                var fieldValues = byPostAndField[(postId, field.Id)].ToList();
                row[field.Key] = FormatField(field, fieldValues, relationTitles, filePreviews);
            }
            result[postId] = row;
        }

        return result;
    }

    static string? FormatScalar(PostScalarStorage? value)
        => value?.StringShort ?? value?.StringText ?? value?.Bool?.ToString().ToLowerInvariant()
            ?? value?.Int?.ToString(CultureInfo.InvariantCulture) ?? value?.Long?.ToString(CultureInfo.InvariantCulture)
            ?? value?.Float?.ToString(CultureInfo.InvariantCulture) ?? value?.Decimal?.ToString(CultureInfo.InvariantCulture)
            ?? value?.DateTime?.ToString("g", CultureInfo.InvariantCulture);

    /// <summary>Батчем подгружает заголовки целей связей по всем полям-отношениям</summary>
    async Task<Dictionary<Guid, string>> LoadRelationTitlesAsync(List<MetaFieldDto> fields,
                                                                 List<PostMetaValueEntity> values,
                                                                 CancellationToken cancellationToken)
    {
        var titles = new Dictionary<Guid, string>();
        foreach (var field in fields.Where(f => f.IsTypeRelation && !string.IsNullOrEmpty(f.ModelName)))
        {
            var ids = values.Where(v => v.MetaFieldId == field.Id && v.ModelId is not null)
                            .Select(v => v.ModelId!.Value)
                            .Distinct()
                            .ToArray();
            if (ids.Length == 0) continue;

            var rootModelName = field.ModelName!.Split('.', 2)[0];
            var provider = _metaModelTypesLocator.GetMetaRelationModelProvider(rootModelName, _serviceProvider);
            if (provider is null) continue;

            var summaries = await provider.GetIds(field.ModelName, ids, cancellationToken);
            foreach (var summary in summaries.Values)
            {
                titles.TryAdd(summary.Id, summary.Title);
            }
        }

        return titles;
    }

    async Task<Dictionary<Guid, string>> LoadFilePreviewsAsync(List<MetaFieldDto> fields,
                                                               List<PostMetaValueEntity> values,
                                                               CancellationToken cancellationToken)
    {
        var previews = new Dictionary<Guid, string>();

        var fileFields = fields.Where(f => f.Type is MetaFieldType.File or MetaFieldType.Image).ToList();
        if (fileFields.Count == 0) return previews;

        var fieldIds = fileFields.Select(f => f.Id).ToList();
        var fileIds = values.Where(v => fieldIds.Contains(v.MetaFieldId) && v.ModelId is not null)
                            .Select(v => v.ModelId!.Value)
                            .Distinct()
                            .ToArray();
        if (fileIds.Length == 0) return previews;

        var resolver = new ImagePreviewResolver(new(), _optionService.FileHostingInfo());
        var files = await _marsDbContext.Files.AsNoTracking()
                                              .Where(f => fileIds.Contains(f.Id))
                                              .ToListAsync(cancellationToken);
        foreach (var file in files)
        {
            previews.TryAdd(file.Id, resolver.ResolvePreview(file));
        }

        return previews;
    }

    static string? FormatField(MetaFieldDto field,
                               List<PostMetaValueEntity> fieldValues,
                               IReadOnlyDictionary<Guid, string> relationTitles,
                               IReadOnlyDictionary<Guid, string> filePreviews)
    {
        if (fieldValues.Count == 0) return null;
        var first = fieldValues[0];

        switch (field.Type)
        {
            case MetaFieldType.String: return first.StringShort;
            case MetaFieldType.Text: return first.StringText;
            case MetaFieldType.Bool: return first.Bool?.ToString().ToLowerInvariant();
            case MetaFieldType.Int: return first.Int?.ToString(CultureInfo.InvariantCulture);
            case MetaFieldType.Long: return first.Long?.ToString(CultureInfo.InvariantCulture);
            case MetaFieldType.Float: return first.Float?.ToString(CultureInfo.InvariantCulture);
            case MetaFieldType.Decimal: return first.Decimal?.ToString(CultureInfo.InvariantCulture);
            case MetaFieldType.DateTime: return first.DateTime?.ToString("g", CultureInfo.InvariantCulture);

            case MetaFieldType.Select:
            case MetaFieldType.SelectMany:
                return FormatChoice(field, first.VariantId, first.VariantsIds ?? []);

            case MetaFieldType.Relation:
                return string.Join(", ", fieldValues
                    .Where(v => v.ModelId is not null)
                    .Select(v => relationTitles.GetValueOrDefault(v.ModelId!.Value))
                    .Where(t => t is not null));

            case MetaFieldType.File:
            case MetaFieldType.Image:
                return string.Join(", ", fieldValues
                    .Where(v => v.ModelId is not null)
                    .Select(v => filePreviews.GetValueOrDefault(v.ModelId!.Value))
                    .Where(t => t is not null));

            default:
                return null;
        }
    }

    static string? FormatChoice(MetaFieldDto field, Guid? variantId, Guid[] variantsIds)
    {
        if (field.Type == MetaFieldType.Select)
        {
            var variant = field.Variants?.FirstOrDefault(v => v.Id == variantId);
            return variant is null ? null : VariantDisplay(variant);
        }

        return string.Join(", ", variantsIds.Select(id => field.Variants?.FirstOrDefault(v => v.Id == id))
            .OfType<MetaFieldVariantDto>().Select(VariantDisplay));
    }

    static string VariantDisplay(MetaFieldVariantDto variant)
        => string.IsNullOrEmpty(variant.Title) ? variant.Key : variant.Title;
}
