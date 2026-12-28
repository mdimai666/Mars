using Mars.Cms.Contracts.MetaFields;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Mars.Forms.Contracts;

namespace Mars.WebApiClient.Interfaces;

public interface IPostTypeServiceClient
{
    Task<PostTypeDetailResponse?> Get(Guid id);

    /// <summary>
    /// Создает Тип записи
    /// </summary>
    /// <param name="request"></param>
    /// <returns></returns>
    /// <exception cref="MarsValidationException"></exception>
    /// <exception cref="UserActionException"></exception>
    Task<PostTypeSummaryResponse> Create(CreatePostTypeRequest request);
    Task<PostTypeSummaryResponse> Update(UpdatePostTypeRequest request);
    Task<ListDataResult<PostTypeListItemResponse>> List(ListPostTypeQueryRequest filter);
    Task<PagingResult<PostTypeListItemResponse>> ListTable(TablePostTypeQueryRequest filter);
    Task Delete(Guid id, uint? expectedVersion = null);
    Task DeleteMany(Guid[] ids);
    Task<PostTypeEditViewModel> GetEditModel(Guid id);

    Task<UserActionResult> PostTypeImport(string json);
    Task<UserActionResult> PostTypeImport(string json, string asPostType);

    Task<IReadOnlyCollection<MetaRelationModelResponse>> AllMetaRelationsStructure();
    Task<ListDataResult<MetaValueRelationModelSummaryResponse>> ListMetaValueRelationModels(MetaValueRelationModelsListQueryRequest request);
    Task<IReadOnlyDictionary<Guid, MetaValueRelationModelSummaryResponse>> GetMetaValueRelationModels(string modelName, Guid[] ids);
    Task<PostTypePresentationEditViewModel> GetPresentationEditModel(Guid id);
    Task UpdatePresentation(UpdatePostTypePresentationRequest request);

    /// <summary>Определение формы редактирования поста типа; <paramref name="saved"/> = false — дерево по умолчанию</summary>
    Task<FormDefinition?> GetFormDefinition(Guid id, bool saved = true);
}
