using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace Mars.Cms.Abstractions.Dto.Posts;

public static class PostQueryProjection
{
    public const string SelectorField = "selectExpression";

    private static readonly ConditionalWeakTable<Type, Func<IEnumerable<PostQueryModel>, IQueryable>> _projections = new();

    public static IQueryable Apply(IEnumerable<PostQueryModel> posts, Type modelType)
        => _projections.GetValue(modelType, BuildProjection)(posts);

    private static Func<IEnumerable<PostQueryModel>, IQueryable> BuildProjection(Type modelType)
    {
        var selector = (LambdaExpression)modelType.GetField(SelectorField)!.GetValue(null)!;
        var modelProjection = typeof(PostQueryProjection).GetMethod(nameof(Project),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MakeGenericMethod(modelType);
        return (Func<IEnumerable<PostQueryModel>, IQueryable>)modelProjection.Invoke(null, [selector])!;
    }

    private static Func<IEnumerable<PostQueryModel>, IQueryable> Project<T>(Expression<Func<PostQueryModel, T>> selector)
    {
        var project = selector.Compile();
        return posts => posts.Select(project).AsQueryable();
    }
}
