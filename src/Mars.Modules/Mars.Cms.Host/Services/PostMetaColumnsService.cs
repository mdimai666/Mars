using System.Globalization;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Contexts;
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

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, string?>>> FormatAsync(
        IReadOnlyCollection<PostSummary> posts, CancellationToken cancellationToken)
    {
        var rows = posts.Where(post => post.GridCells is { Count: > 0 }).ToArray();
        var cells = rows.SelectMany(post => post.GridCells!).ToArray();
        var relationTitles = await LoadRelationTitlesAsync(cells, cancellationToken);
        var filePreviews = await LoadFilePreviewsAsync(cells, cancellationToken);

        return rows.ToDictionary(post => post.Id, post => (IReadOnlyDictionary<string, string?>)post.GridCells!
            .ToDictionary(cell => cell.Field.Key, cell => FormatField(cell, relationTitles, filePreviews)));
    }

    private async Task<Dictionary<(string Model, Guid Id), string>> LoadRelationTitlesAsync(
        IEnumerable<PostGridCell> cells, CancellationToken cancellationToken)
    {
        var titles = new Dictionary<(string, Guid), string>();
        var models = cells.Where(cell => cell.Field.Type == MetaFieldType.Relation &&
                cell.Field.ModelName is { Length: > 0 } model && !IsPostModel(model))
            .GroupBy(cell => cell.Field.ModelName!);
        foreach (var model in models)
        {
            var ids = GetModelIds(model);
            if (ids.Length == 0) continue;

            var provider = _metaModelTypesLocator.GetMetaRelationModelProvider(model.Key.Split('.', 2)[0], _serviceProvider);
            if (provider is null) continue;

            var summaries = await provider.GetIds(model.Key, ids, cancellationToken);
            foreach (var summary in summaries.Values)
                titles.TryAdd((model.Key, summary.Id), summary.Title);
        }

        return titles;
    }

    private async Task<Dictionary<Guid, string>> LoadFilePreviewsAsync(
        IEnumerable<PostGridCell> cells, CancellationToken cancellationToken)
    {
        var ids = GetModelIds(cells.Where(cell => cell.Field.Type is MetaFieldType.File or MetaFieldType.Image));
        if (ids.Length == 0) return [];

        var resolver = new ImagePreviewResolver(new(), _optionService.FileHostingInfo());
        var files = await _marsDbContext.Files.AsNoTracking().Where(file => ids.Contains(file.Id)).ToListAsync(cancellationToken);
        return files.ToDictionary(file => file.Id, file => resolver.ResolvePreview(file));
    }

    private static Guid[] GetModelIds(IEnumerable<PostGridCell> cells)
        => cells.SelectMany(cell => cell.Values).Select(value => value.ModelId).OfType<Guid>().Distinct().ToArray();

    private static bool IsPostModel(string model)
        => model == "Post" || model.StartsWith("Post.", StringComparison.Ordinal);

    private static string? FormatField(PostGridCell cell,
        IReadOnlyDictionary<(string Model, Guid Id), string> relationTitles,
        IReadOnlyDictionary<Guid, string> filePreviews)
    {
        if (cell.Values.Count == 0) return null;
        var field = cell.Field;
        var first = cell.Values[0];

        return field.Type switch
        {
            MetaFieldType.String => first.StringShort,
            MetaFieldType.Text => first.StringText,
            MetaFieldType.Bool => first.Bool?.ToString().ToLowerInvariant(),
            MetaFieldType.Int => first.Int?.ToString(CultureInfo.InvariantCulture),
            MetaFieldType.Long => first.Long?.ToString(CultureInfo.InvariantCulture),
            MetaFieldType.Float => first.Float?.ToString(CultureInfo.InvariantCulture),
            MetaFieldType.Decimal => first.Decimal?.ToString(CultureInfo.InvariantCulture),
            MetaFieldType.DateTime => first.DateTime?.ToString("g", CultureInfo.InvariantCulture),
            MetaFieldType.Select or MetaFieldType.SelectMany => FormatChoice(field, first.VariantId, first.VariantsIds ?? []),
            MetaFieldType.Relation when field.ModelName is { } model && IsPostModel(model) => cell.PostTitles ?? "",
            MetaFieldType.Relation => string.Join(", ", cell.Values.Select(value => value.ModelId is Guid id
                ? relationTitles.GetValueOrDefault((field.ModelName ?? "", id)) : null).OfType<string>()),
            MetaFieldType.File or MetaFieldType.Image => string.Join(", ", cell.Values.Select(value => value.ModelId is Guid id
                ? filePreviews.GetValueOrDefault(id) : null).OfType<string>()),
            _ => null,
        };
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
