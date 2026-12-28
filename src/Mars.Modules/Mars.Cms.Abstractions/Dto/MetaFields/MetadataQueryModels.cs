using System.Text.Json.Nodes;
using Mars.Core.Interfaces;

namespace Mars.Cms.Abstractions.Dto.MetaFields;

public sealed record PostStatusQueryModel(Guid Id, Guid PostTypeId, string Title, string Slug, string Color, int Order,
    DateTimeOffset CreatedAt, DateTimeOffset? ModifiedAt) : IHasId;

public sealed record PostTypePresentationQueryModel(Guid PostTypeId, string? ListViewTemplateSourceUri, JsonNode? GridSettings);

public sealed record PostFieldQueryModel : MetaFieldDto
{
    public Guid? PostTypeId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
}

public sealed record NonPostFieldQueryModel : MetaFieldDto
{
    public Guid? UserTypeId { get; init; }
    public Guid? PostCategoryTypeId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
}

public sealed record PostValueQueryModel : MetaValueDetailBase, IHasId
{
    public Guid PostId { get; init; }
    public Guid MetaFieldId { get; init; }
    public MetaFieldDto? MetaField { get; init; }
    public int Type { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
}

public sealed record PostCategoryValueQueryModel : MetaValueDetailBase, IHasId
{
    public Guid PostCategoryId { get; init; }
    public Guid MetaFieldId { get; init; }
    public MetaFieldDto? MetaField { get; init; }
    public int Type { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ModifiedAt { get; init; }
}

public sealed record MetaSequenceQueryModel(Guid Id, Guid MetaFieldId, string ScopeKey, long LastValue,
    DateTimeOffset CreatedAt, DateTimeOffset? ModifiedAt) : IHasId;
