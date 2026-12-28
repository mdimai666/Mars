using Mars.Cms.Abstractions.Forms;
using Mars.Cms.Abstractions.Repositories;
using Mars.Core.Exceptions;
using Mars.Forms.Abstractions;
using Mars.Forms.Contracts;

namespace Mars.Cms.Host.Services;

/// <summary>
/// Провайдер формы поста в общем слое форм: отдаёт определение дерева (системные слоты
/// <c>SystemFieldsCatalog</c> + метаполя типа), нормализованное сохранённой раскладкой типа.
/// </summary>
internal class PostFormProvider(IPostTypeRepository postTypeRepository,
                                IFormDefinitionNormalizer formNormalizer) : IFormDataProvider
{
    public string OwnerModel => PostFormBuilder.OwnerModelWildcard;

    public async Task<FormDefinition> GetFormAsync(FormContext context, CancellationToken cancellationToken)
    {
        var typeName = PostFormBuilder.PostTypeName(context.OwnerModel);
        var postType = await postTypeRepository.GetDetailByName(typeName, cancellationToken) ?? throw new NotFoundException();

        return PostFormBuilder.Build(postType, formNormalizer, context.Client);
    }
}
