using Mars.Cms.Abstractions.Dto.MetaFields;
using Mars.Cms.Abstractions.Dto.PostTypes;
using Mars.Cms.Contracts.PostTypes;
using Mars.Contracts.Common;
using Mars.Forms.Contracts;

namespace Mars.Cms.Abstractions.Services;

public interface IPostTypeService
{
    Task<PostTypeSummary?> Get(Guid id, CancellationToken cancellationToken);
    Task<PostTypeDetail?> GetDetail(Guid id, CancellationToken cancellationToken);
    Task<ListDataResult<PostTypeSummary>> List(ListPostTypeQuery query, CancellationToken cancellationToken);
    Task<PagingResult<PostTypeSummary>> ListTable(ListPostTypeQuery query, CancellationToken cancellationToken);
    Task<PostTypeDetail> Create(CreatePostTypeQuery query, CancellationToken cancellationToken);
    Task<PostTypeEditViewModel> GetEditModel(Guid id, CancellationToken cancellationToken);
    Task<PostTypeDetail> Update(UpdatePostTypeQuery query, CancellationToken cancellationToken);
    Task<PostTypeSummary> Delete(Guid id, CancellationToken cancellationToken, uint? expectedVersion = null);
    Task<IReadOnlyCollection<PostTypeSummary>> DeleteMany(DeleteManyPostTypeQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyCollection<MetaRelationModel>> AllMetaRelationsStructure();
    Task<ListDataResult<MetaValueRelationModelSummary>> ListMetaValueRelationModels(MetaValueRelationModelsListQuery query, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<Guid, MetaValueRelationModelSummary>> GetMetaValueRelationModels(string modelName, Guid[] ids, CancellationToken cancellationToken);
    Task UpdatePresentation(UpdatePostTypePresentationQuery query, CancellationToken cancellationToken);
    Task<PostTypePresentationEditViewModel?> GetPresentationEditModel(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Определение формы редактирования поста типа. <paramref name="saved"/> = false — дерево
    /// по умолчанию, без сохранённой раскладки (сброс в дизайнере формы).
    /// </summary>
    Task<FormDefinition?> GetFormDefinition(Guid id, bool saved, CancellationToken cancellationToken);
}
