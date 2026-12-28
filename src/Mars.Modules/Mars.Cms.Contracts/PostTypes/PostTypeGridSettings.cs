using Mars.Cms.Contracts.MetaFields;

namespace Mars.Cms.Contracts.PostTypes;

/// <summary>
/// Настройки грида постов типа в админке: порядок и видимость колонок, сортировка по умолчанию.
/// Ключи колонок — базовые колонки (<see cref="PostTypeGridConstants"/>) или ключи мета-полей типа.
/// Колонки, отсутствующие в списке (например, добавленные позже), грид показывает в конце.
/// </summary>
public record PostTypeGridSettings
{
    public IReadOnlyCollection<PostTypeGridColumn> Columns { get; init; } = [];

    /// <summary>Ключ колонки сортировки по умолчанию; пусто — дефолтная сортировка грида</summary>
    public string? SortKey { get; init; }

    public bool SortDescending { get; init; }
}

public record PostTypeGridColumn
{
    public required string Key { get; init; }
    public bool Visible { get; init; } = true;
}

/// <summary>Ключи базовых (не мета-) колонок грида постов — ключи <see cref="SystemFieldsCatalog"/></summary>
public static class PostTypeGridConstants
{
    public const string Title = SystemFieldsCatalog.Title;
    public const string Categories = SystemFieldsCatalog.Categories;
    public const string Status = SystemFieldsCatalog.Status;
    public const string Author = SystemFieldsCatalog.Author;
    public const string CreatedAt = SystemFieldsCatalog.CreatedAt;

    public const string MetaSortPrefix = "meta.";

    public static bool UsesScalarStorage(MetaFieldType type, bool isNullable, bool isMultiple)
        => isNullable && !isMultiple && type is MetaFieldType.Bool or MetaFieldType.Int or MetaFieldType.Long
            or MetaFieldType.Float or MetaFieldType.Decimal or MetaFieldType.DateTime or MetaFieldType.String or MetaFieldType.Text;

    public static IReadOnlyList<string> BaseColumns { get; } = PostTypeGridColumns.BaseKeys;
}
