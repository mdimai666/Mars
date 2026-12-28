using System.Text.Json;
using Mars.Identity.Abstractions.Interfaces;

namespace Mars.Data.Repositories.Helpers;

internal static class CmsUserContext
{
    internal static string Serialize(IRequestContext request)
    {
        var user = request.User;
        return JsonSerializer.Serialize(new
        {
            user_id = user?.Id,
            roles = user?.Roles ?? [],
        });
    }
}
