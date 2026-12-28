using System.Text.Json;
using Mars.Identity.Abstractions.Interfaces;

namespace Mars.Data.Repositories.Helpers;

public sealed class CmsUserContext(IRequestContext request)
{
    private (Guid UserId, string Payload)? _trustedActor;

    public Guid? UserId => _trustedActor?.UserId ?? request.User?.Id;

    // Set only by trusted code in a dedicated service scope for the operation.
    public void SetTrustedActor(Guid userId, IReadOnlyCollection<string> roles)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(userId, Guid.Empty);
        _trustedActor = (userId, SerializeActor(userId, roles));
    }

    public string Serialize()
    {
        if (_trustedActor is { } actor)
            return actor.Payload;

        var user = request.User;
        return SerializeActor(user?.Id, user?.Roles ?? []);
    }

    private static string SerializeActor(Guid? userId, IReadOnlyCollection<string> roles)
        => JsonSerializer.Serialize(new { user_id = userId, roles });
}
