using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using Mars.Cms.Contracts.PostTypes;

namespace Mars.Cms.Contracts.PostJsons;

public record CreatePostJsonRequest
{
    public Guid? Id { get; init; }

    [Required]
    public string Title { get; init; } = default!;

    [StringLength(PostTypeConstants.TypeNameMaxLength, MinimumLength = PostTypeConstants.TypeNameMinLength)]
    [Required]
    public required string Type { get; init; }

    public string? Slug { get; init; }
    public IReadOnlyCollection<string> Tags { get; init; } = [];

    public string? Content { get; init; }
    public string? Status { get; init; }
    public string? Excerpt { get; init; }
    public string? LangCode { get; init; }
    public IReadOnlyCollection<Guid>? CategoryIds { get; init; }

    /// <summary>
    /// Значения мета-полей по ключам; массив для полей с мульти-значениями (Relation/File/Image)
    /// </summary>
    public IReadOnlyDictionary<string, JsonNode>? Meta { get; init; }

}

public record UpdatePostJsonRequest
{
    public long? ExpectedVersion { get; init; }

    public required Guid Id { get; init; }

    [Required]
    public required string Title { get; init; }

    [StringLength(PostTypeConstants.TypeNameMaxLength, MinimumLength = PostTypeConstants.TypeNameMinLength)]
    [Required]
    public required string Type { get; init; }

    [Required]
    public required string Slug { get; init; }
    public required IReadOnlyCollection<string> Tags { get; init; }

    public required string? Content { get; init; }
    public required string? Status { get; init; }
    public required string? Excerpt { get; init; }
    public required string? LangCode { get; init; }
    public IReadOnlyCollection<Guid>? CategoryIds { get; init; }

    /// <summary>
    /// Значения мета-полей по ключам; массив для полей с мульти-значениями (Relation/File/Image)
    /// </summary>
    public required IReadOnlyDictionary<string, JsonNode>? Meta { get; init; }

}
