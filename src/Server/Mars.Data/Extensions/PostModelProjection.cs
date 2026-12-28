using System.Linq.Expressions;
using Mars.Data.Contexts;
using Mars.Data.Entities;

namespace Mars.Data.Extensions;

public static class PostModelProjection
{
    public const string SelectorFieldName = "selectExpression";

    public static IQueryable Apply(MarsDbContext db, IQueryable<PostEntity> posts, Type modelType)
    {
        var selector = (LambdaExpression)modelType.GetField(SelectorFieldName)!.GetValue(null)!;
        if (db.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL")
        {
            var body = new CmsMetaValuesRewriter(db).Visit(selector.Body);
            selector = Expression.Lambda(selector.Type, body, selector.Parameters);
        }

        var query = Expression.Call(typeof(Queryable), nameof(Queryable.Select), [typeof(PostEntity), modelType],
                                    posts.Expression, Expression.Quote(selector));
        return posts.Provider.CreateQuery(query);
    }

    private sealed class CmsMetaValuesRewriter(MarsDbContext db) : ExpressionVisitor
    {
        protected override Expression VisitMember(MemberExpression node)
        {
            if (node.Member.DeclaringType != typeof(PostEntity) || node.Member.Name != nameof(PostEntity.MetaValues))
                return base.VisitMember(node);

            var postId = Expression.Property(node.Expression!, nameof(PostEntity.Id));
            return Expression.Call(Expression.Constant(db), nameof(MarsDbContext.ReadCmsPostMetaValues), null,
                                   Expression.NewArrayInit(typeof(Guid), postId),
                                   Expression.Constant(null, typeof(Guid[])),
                                   Expression.Constant(false));
        }
    }
}
