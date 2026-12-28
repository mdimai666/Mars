using Mars.Cms.Abstractions;
using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.Posts;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Abstractions.Forms;
using Mars.Cms.Abstractions.Mappings.Posts;
using Mars.Cms.Abstractions.Mappings.PostTypes;
using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.Posts;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Core.Extensions;
using Mars.Core.Features;
using Mars.Forms.Abstractions;
using Mars.Identity.Abstractions.Interfaces;
using Mars.Server.Abstractions.Managers;
using Mars.Server.Abstractions.Managers.Extensions;
using Mars.Server.Abstractions.Validators;

namespace Mars.Cms.Host.Services;

internal class PostService : IPostService
{
    private readonly IPostRepository _postRepository;
    private readonly IPostTypeRepository _postTypeRepository;
    private readonly IMetaModelTypesLocator _metaModelTypesLocator;
    private readonly IEventManager _eventManager;
    private readonly IRequestContext _requestContext;
    private readonly IValidatorFactory _validatorFactory;
    private readonly IPostTransformer _postTransformer;
    private readonly IMetaValuesGeneratorService _metaValuesGenerator;
    private readonly IFormDefinitionNormalizer _formNormalizer;

    public PostService(
        IPostRepository postRepository,
        IPostTypeRepository postTypeRepository,
        IMetaModelTypesLocator metaModelTypesLocator,
        IEventManager eventManager,
        IRequestContext requestContext,
        IValidatorFactory validatorFactory,
        IPostTransformer postTransformer,
        IMetaValuesGeneratorService metaValuesGenerator,
        IFormDefinitionNormalizer formNormalizer)
    {
        _postRepository = postRepository;
        _postTypeRepository = postTypeRepository;
        _metaModelTypesLocator = metaModelTypesLocator;
        _eventManager = eventManager;
        _requestContext = requestContext;
        _validatorFactory = validatorFactory;
        _postTransformer = postTransformer;
        _metaValuesGenerator = metaValuesGenerator;
        _formNormalizer = formNormalizer;
    }

    public Task<PostSummary?> Get(Guid id, CancellationToken cancellationToken)
        => _postRepository.Get(id, cancellationToken);

    public async Task<PostDetail?> GetDetail(Guid id, bool renderContent = true, CancellationToken cancellationToken = default)
    {
        var post = await _postRepository.GetDetail(id, cancellationToken);

        if (!renderContent || post is null) return post;

        return await _postTransformer.Transform(post, cancellationToken);
    }

    public async Task<PostDetail?> GetDetailBySlug(string slug, string type, bool renderContent = true, CancellationToken cancellationToken = default)
    {
        var post = await _postRepository.GetDetailBySlug(slug, type, cancellationToken);
        if (!renderContent || post is null) return post;

        return await _postTransformer.Transform(post, cancellationToken);
    }

    public async Task<ListDataResult<PostSummary>> List(ListPostQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);
        return await _postRepository.List(query, cancellationToken);
    }

    public async Task<PagingResult<PostSummary>> ListTable(ListPostQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);
        return await _postRepository.ListTable(query, cancellationToken);
    }

    public async Task<PostDetail> Create(CreatePostQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);

        var postType = _metaModelTypesLocator.GetPostTypeByName(query.Type);
        if (postType is not null)
        {
            query = await _metaValuesGenerator.ApplyAsync(postType, query, cancellationToken);
        }

        var id = await _postRepository.Create(query, cancellationToken);
        var created = await GetDetail(id, renderContent: false, cancellationToken);

        var payload = new ManagerEventPayload(_eventManager.Defaults.PostAdd(created.Type), created);//TODO: сделать явный тип.
        _eventManager.TriggerEvent(payload);

        return created;
    }

    /// <summary>
    /// Single-тип: единственная запись типа — отдаёт существующую, при первом обращении
    /// создаёт из бланка (заголовок = имя типа, слаг генерируется сервером,
    /// дефолты мета-полей материализуются значениями).
    /// </summary>
    public async Task<PostDetail> GetOrCreateSingleAsync(string typeName, CancellationToken cancellationToken)
    {
        var postType = _metaModelTypesLocator.GetPostTypeByName(typeName)
                        ?? throw new NotFoundException($"post type '{typeName}' not exist");

        if (!postType.EnabledFeatures.Contains(PostTypeConstants.Features.Single))
            throw MarsValidationException.FromSingleError(nameof(typeName), $"post type '{typeName}' is not single");

        var existing = await _postRepository.GetFirstByTypeAsync(typeName, cancellationToken);
        if (existing is not null) return existing;

        var blank = GetPostBlank(postType);

        var baseSlug = TextTool.TranslateToPostSlug(postType.Title);
        if (!TextTool.IsValidSlug(baseSlug)) baseSlug = postType.TypeName;

        var slug = baseSlug;
        for (var suffix = 2; await _postRepository.ExistAsync(typeName, slug, cancellationToken); suffix++)
            slug = $"{baseSlug}-{suffix}";

        var metaValues = postType.MetaFields
                                 .Where(mf => mf.Type != MetaFieldType.Query)
                                 .Where(mf => !mf.Disabled)
                                 .Where(mf => !mf.IsMultiple) // множественные — бланк из нуля строк
                                 .Select(mf => ModifyMetaValueDetailQuery.GetBlank(mf))
                                 .ToList();

        var query = new CreatePostQuery
        {
            Title = postType.Title,
            Type = postType.TypeName,
            Slug = slug,
            Tags = blank.Tags,
            UserId = blank.Author.Id,
            Status = blank.Status,
            Content = blank.Content,
            Excerpt = blank.Excerpt,
            LangCode = blank.LangCode,
            CategoryIds = blank.CategoryIds,
            MetaValues = metaValues,
        };

        return await Create(query, cancellationToken);
    }

    public async Task<PostDetail> Update(UpdatePostQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);

        var version = await _postRepository.Update(query, cancellationToken);
        var detail = await GetDetail(query.Id, renderContent: false, cancellationToken);
        var updated = detail with { Version = version };

        var payload = new ManagerEventPayload(_eventManager.Defaults.PostUpdate(updated.Type), updated);
        _eventManager.TriggerEvent(payload);

        return updated;
    }

    public async Task<PostSummary> Delete(Guid id, CancellationToken cancellationToken, long? expectedVersion = null)
    {
        await _validatorFactory.ValidateAndThrowAsync<Guid, DeletePostQueryValidator>(id, cancellationToken);

        var post = await Get(id, cancellationToken) ?? throw new NotFoundException();

        await _postRepository.DeleteMany(new Dictionary<Guid, long> { [id] = expectedVersion ?? post.Version }, cancellationToken);

        var payload = new ManagerEventPayload(_eventManager.Defaults.PostDelete(post.Type), post);
        _eventManager.TriggerEvent(payload);
        return post;
    }

    public async Task<IReadOnlyCollection<PostSummary>> DeleteMany(DeleteManyPostQuery query, CancellationToken cancellationToken)
    {
        await _validatorFactory.ValidateAndThrowAsync(query, cancellationToken);

        var posts = await _postRepository.ListAll(new() { Type = null, Ids = query.Ids }, cancellationToken);

        if (posts.Count != query.Ids.Distinct().Count()) throw new NotFoundException();
        await _postRepository.DeleteMany(posts.ToDictionary(item => item.Id, item => item.Version), cancellationToken);

        foreach (var post in posts)
        {
            var payload = new ManagerEventPayload(_eventManager.Defaults.PostDelete(post.Type), post);
            _eventManager.TriggerEvent(payload);
        }
        return posts;
    }

    #region EDIT_MODEL
    public async Task<PostEditViewModel> GetEditModel(Guid id, CancellationToken cancellationToken)
    {
        var post = await _postRepository.GetPostEditDetail(id, cancellationToken) ?? throw new NotFoundException();
        var postType = await _postTypeRepository.GetDetailByName(post.Type, cancellationToken) ?? throw new NotFoundException();

        return BuildEditModel(post, postType);
    }

    public async Task<PostEditViewModel> GetEditModelBlank(string type, CancellationToken cancellationToken)
    {
        var postType = await _postTypeRepository.GetDetailByName(type, cancellationToken) ?? throw new NotFoundException();

        return BuildEditModel(GetPostBlank(postType), postType);
    }

    private PostEditViewModel BuildEditModel(PostEditDetail post, PostTypeDetail postType)
    {
        var metaValues = MetaValuesEnricher.EnrichWithBlankMetaValuesFromMetaValues(post.MetaValues, postType.MetaFields);

        return new()
        {
            Post = (post with { MetaValues = metaValues }).ToResponse(),
            PostType = postType.ToResponse(),
            Form = PostFormBuilder.Build(postType, _formNormalizer),
        };
    }

    public PostEditDetail GetPostBlank(PostTypeDetail postType)
    {
        var user = _requestContext.User;

        var isStatusSupport = postType.EnabledFeatures.Contains(PostTypeConstants.Features.Status);
        var status = (isStatusSupport ? postType.PostStatusList.FirstOrDefault()?.Slug : null) ?? "";

        var author = new PostAuthor()
        {
            Id = user?.Id ?? Guid.Empty,
            UserName = user?.UserName ?? "",
            DisplayName = string.Join(' ', Tools.TrimNulls([user?.LastName, user?.FirstName])),
        };

        return new()
        {
            Id = Guid.Empty,
            Slug = "",
            Title = "",
            Content = "",
            Excerpt = "",
            CreatedAt = DateTimeOffset.Now,
            ModifiedAt = null,
            LangCode = "",
            Status = status,
            Tags = [],
            Type = postType.TypeName,

            Author = author,
            MetaValues = [],
            CategoryIds = [],
        };
    }
    #endregion

    public CreatePostQuery EnrichQuery(CreatePostRequest request)
    {
        new PostTypeNameValidator(request.Type, _metaModelTypesLocator);
        var postType = _metaModelTypesLocator.GetPostTypeByName(request.Type);

        var createQuery = request.ToQuery(_requestContext.User.Id, postType.MetaFields.ToDictionary(s => s.Id));

        return createQuery;
    }

    public UpdatePostQuery EnrichQuery(UpdatePostRequest request)
    {
        new PostTypeNameValidator(request.Type, _metaModelTypesLocator);
        var postType = _metaModelTypesLocator.GetPostTypeByName(request.Type);

        var updateQuery = request.ToQuery(_requestContext.User.Id, postType.MetaFields.ToDictionary(s => s.Id));

        return updateQuery;
    }

}
