using System.ComponentModel.DataAnnotations;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Data.Entities;
using Mars.Server.Abstractions.Extensions;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Mars.MetaModelGenerator;

internal class MetaEntityTypeProvider : IMetaEntityTypeProvider
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MetaEntityTypeProvider> _logger;

    public MetaEntityTypeProvider(IServiceScopeFactory scopeFactory, ILogger<MetaEntityTypeProvider> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    private async Task<Dictionary<string, MetaTypeInfo>> PrepateData()
    {
        var postTypeList = await _scopeFactory.ExecuteScopedAsync(
            (IPostTypeRepository repository) => repository.ListAllDetail(CancellationToken.None));

        var dict = new Dictionary<string, MetaTypeInfo>();

        foreach (var postType in postTypeList.Where(type => !type.Disabled))
        {
            // Query-поля вычислимые и не имеют хранимой колонки — в Mto-модель не попадают.
            // Ключи-невалидные C#-идентификаторы (цифра/пробел/кириллица) не скомпилировать —
            // поле пропускается, иначе падает компиляция ВСЕХ Mto-моделей.
            var fields = new List<MetaFieldEntity>();
            foreach (var field in postType.MetaFields.Where(field => field.Type != MetaFieldType.Query))
            {
                if (!SyntaxFacts.IsValidIdentifier(field.Key))
                {
                    _logger.LogWarning("MetaField '{Key}' of post type '{TypeName}' is not a valid C# identifier — skipped in Mto model", field.Key, postType.TypeName);
                    continue;
                }

                fields.Add(new MetaFieldEntity
                {
                    Id = field.Id, Title = field.Title, Key = field.Key, Type = (EMetaFieldType)field.Type,
                    Description = field.Description, Hidden = field.Hidden, ModelName = field.ModelName,
                });
            }

            dict.Add(postType.TypeName,
                new MetaTypeInfo(
                    GenSourceCodeMasterHelper.GetNormalizedTypeName(postType.TypeName),
                    typeof(PostEntity),
                    fields.ToArray(),
                    new DisplayAttribute() { Name = postType.Title, Description = "" })
                );
        }

        return dict;
    }

    public async Task<string> GenerateMetaTypesSourceCode()
    {
        var dict = await PrepateData();
        var runtimeMetaTypeCompiler = new RuntimeMetaTypeCompiler();
        var metaModelTypesResolverDict = _getInternalTypes.Concat(dict.ToDictionary(s => $"Post.{s.Key}", s => new MetaModelResolveTypeInfo(true, s.Value.NewClassName, null))).ToDictionary();

        return runtimeMetaTypeCompiler.GenerateFullSourceCode(dict.Values.ToArray(), metaModelTypesResolverDict, true);
    }

    public async Task<IReadOnlyCollection<MtoModelInfo>> GenerateMetaTypes(/*pass external types*/)
    {
        var dict = await PrepateData();
        var runtimeMetaTypeCompiler = new RuntimeMetaTypeCompiler();
        var metaModelTypesResolverDict = _getInternalTypes.Concat(dict.ToDictionary(s => $"Post.{s.Key}", s => new MetaModelResolveTypeInfo(true, s.Value.NewClassName, null))).ToDictionary();

        var compiledTypesDict = await runtimeMetaTypeCompiler.Compile(dict.Values.ToArray(), metaModelTypesResolverDict);

        return dict.Select(s => new MtoModelInfo
        {
            CreatedType = compiledTypesDict[s.Value.NewClassName],
            KeyName = s.Key,
            BaseEntityType = s.Value.BaseEntityType
        }).ToList();
    }

    /// <summary>
    /// посмотреть - можно ли совместить с
    /// <see cref="IMetaRelationModelProviderHandler"/>
    /// </summary>
    // IMetaRelationModelProviderHandler
    static readonly Dictionary<string, MetaModelResolveTypeInfo> _getInternalTypes =
        new()
        {
            ["Post"] = new(false, null, typeof(PostEntity)),
            ["File"] = new(false, null, typeof(FileEntity)),
            ["Feedback"] = new(false, null, typeof(FeedbackEntity)),
            ["NavMenu"] = new(false, null, typeof(NavMenuEntity)),
            ["User"] = new(false, null, typeof(UserEntity)),
        };

}
