using Mars.Data.Contexts;
using Mars.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Data.Repositories.Helpers;

public static class PostMetaValueReader
{
    public static IQueryable<PostMetaValueEntity> Query(
        MarsDbContext db, Guid[] postIds, Guid[]? fieldIds = null, bool retainUnresolvedReferences = false)
        => db.ReadCmsPostMetaValues(postIds, fieldIds, retainUnresolvedReferences).AsNoTracking();
}
