using System.Collections.Frozen;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Server.Abstractions.Extensions;
using Mars.Server.Abstractions.Startup;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Cms.Host.Services;

internal class MetaModelTypesLocator : IMetaModelTypesLocator, IMarsAppLifetimeService
{
    private sealed record PostTypeCatalog(
        FrozenDictionary<string, PostTypeDetail> ByName,
        FrozenDictionary<Guid, PostTypeDetail> ById);

    private readonly Lock _catalogLock = new();
    private Task<PostTypeCatalog>? _catalog;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDatabaseEntityTypeCatalogService _databaseEntityTypeCatalogService;
    private IReadOnlyDictionary<string, Type>? _metaRelationModelProviderDict;

    public MetaModelTypesLocator(IServiceScopeFactory serviceScopeFactory,
                                IServiceCollection serviceCollection,
                                IDatabaseEntityTypeCatalogService databaseEntityTypeCatalogService)
    {
        _scopeFactory = serviceScopeFactory;
        _databaseEntityTypeCatalogService = databaseEntityTypeCatalogService;

        _metaRelationModelProviderDict ??= serviceCollection.Where(x => x.IsKeyedService
                                            && x.ServiceType == typeof(IMetaRelationModelProviderHandler)
                                            //&& typeof(IMetaRelationModelProviderHandler).IsAssignableFrom(x.ServiceType)
                                            )
                                .Where(s => s.ServiceKey.GetType() == typeof(string))
                                .ToDictionary(g => (string)g.ServiceKey!, g => g.ServiceType);
    }

    private Task<PostTypeCatalog> GetCatalogAsync()
    {
        lock (_catalogLock)
        {
            // Synchronous catalog readers must be able to wait on a load without blocking its continuations.
            if (_catalog is null || _catalog.IsFaulted || _catalog.IsCanceled)
                _catalog = Task.Run(ReadCatalogAsync);

            return _catalog;
        }
    }

    private async Task<PostTypeCatalog> ReadCatalogAsync()
    {
        var types = await _scopeFactory.ExecuteScopedAsync((IPostTypeRepository repo) => repo.ListPublicDetail(CancellationToken.None))
            .ConfigureAwait(false);
        return new(types.ToFrozenDictionary(type => type.TypeName), types.ToFrozenDictionary(type => type.Id));
    }

    private PostTypeCatalog GetCatalog() => GetCatalogAsync().GetAwaiter().GetResult();

    public PostTypeDetail? GetPostTypeById(Guid id) => GetCatalog().ById.GetValueOrDefault(id);

    public PostTypeDetail? GetPostTypeByName(string postTypeName) => GetCatalog().ByName.GetValueOrDefault(postTypeName);

    public bool ExistPostType(Guid id) => GetCatalog().ById.ContainsKey(id);

    public bool ExistPostType(string postTypeName) => GetCatalog().ByName.ContainsKey(postTypeName);

    public IReadOnlyDictionary<string, PostTypeDetail> PostTypesDict() => GetCatalog().ByName;

    public IReadOnlyCollection<string> ListMetaRelationModelProviderKeys()
    {
        return _metaRelationModelProviderDict.Keys is IReadOnlyCollection<string> collection
                    ? collection
                    : _metaRelationModelProviderDict.Keys.ToArray();
    }

    public IMetaRelationModelProviderHandler? GetMetaRelationModelProvider(string modelName, IServiceProvider serviceProvider)
    {
        return serviceProvider.GetKeyedService<IMetaRelationModelProviderHandler>(modelName);
    }

    public IReadOnlyCollection<MetaRelationModel> AllMetaRelationsStructure(IServiceProvider serviceProvider) //TODO: add cache
    {
        var keys = ListMetaRelationModelProviderKeys();

        var list = new List<MetaRelationModel>(keys.Count);

        foreach (var key in keys)
        {
            var provider = GetMetaRelationModelProvider(key, serviceProvider);
            list.Add(provider.Structure());
        }

        return list;
    }

    public void InvalidatePostTypeCatalog()
    {
        lock (_catalogLock)
            _catalog = null;
    }

    public async Task<MetaModelSourceResult?> ResolveEntitySource(string entityName, IPostTypeRepository postTypes,
        CancellationToken cancellationToken)
    {
        var databaseEntity = _databaseEntityTypeCatalogService.ResolveName(entityName);
        if (databaseEntity is not null) return new()
        {
            EntityUri = databaseEntity.EntityUri,
            ModelType = databaseEntity.ModelType,
        };

        var catalog = await GetCatalogAsync().WaitAsync(cancellationToken);
        var postType = catalog.ByName.GetValueOrDefault(entityName) ?? await postTypes.GetDetailByName(entityName, cancellationToken);
        if (postType is not null)
        {
            return new MetaModelSourceResult
            {
                EntityUri = $"/Post/{postType.TypeName}",
                ModelType = typeof(PostQueryModel),
                PostType = postType,
            };
        }

        return null;
    }

    [StartupOrder(10)]
    public Task OnStartupAsync()
    {
        _ = GetCatalogAsync();
        return Task.CompletedTask;
    }
}
