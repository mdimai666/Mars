using System.Collections;
using Mars.Cms.Abstractions.Dto.PostTypes;

namespace Mars.Cms.Abstractions.Services;

/// <summary>
/// Батч-материализация Relation-навигаций в скомпилированных Mto-моделях
/// (в сгенерированном селекте заполняется только {ключ}Id)
/// </summary>
public interface IMtoRelationMaterializer
{
    /// <summary>
    /// Дозаполняет Relation-свойства объектов Mto-типа поста по их {ключ}Id
    /// </summary>
    Task FillAsync(PostTypeDetail postType, IEnumerable items, CancellationToken cancellationToken);
}
