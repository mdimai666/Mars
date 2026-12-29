using Mars.Cms.Abstractions.Repositories;
using Mars.Cms.Abstractions.Services;
using Mars.Contracts.Models;
using Mars.Core.Extensions;
using Mars.Nodes.Abstractions;
using Mars.Nodes.Core;
using Mars.Nodes.Core.Exceptions;
using Mars.QueryLang.Services;
using Mars.WebApp.Nodes.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.WebApp.Nodes.Host.Nodes;

public class AppEntityReadNodeImpl : INodeImplement<AppEntityReadNode>
{
    private readonly IMetaModelTypesLocator _metaModelTypesLocator;

    public AppEntityReadNode Node { get; }
    public IRuntimeNodeScope RNS { get; set; }
    Node INodeImplement.Node => Node;

    public AppEntityReadNodeImpl(AppEntityReadNode node, IRuntimeNodeScope rns, IMetaModelTypesLocator metaModelTypesLocator)
    {
        Node = node;
        RNS = rns;
        _metaModelTypesLocator = metaModelTypesLocator;
    }

    public async Task Execute(NodeMsg input, ExecuteAction callback, ExecutionParameters parameters)
    {
        string expression;
        if (Node.ExpressionInput == NodeExpressionInput.String)
        {
            if (string.IsNullOrEmpty(Node.Expression))
                throw new NodeExecuteException(Node, "Node.Expression is empty");
            expression = Node.Expression;
        }
        else if (Node.ExpressionInput == NodeExpressionInput.Builder)
        {
            if (Node.Query.CallChains.None())
                throw new NodeExecuteException(Node, "Node.Query is empty");
            expression = Node.Query.BuildString();
        }
        else
        {
            throw new NotImplementedException($"Node.ExpressionInput '{Node.ExpressionInput}' is not implement");
        }

        var services = RNS.ServiceProvider;
        var queryLang = services.GetRequiredService<IQueryLangLinqDatabaseQueryHandler>();
        var result = await queryLang.Handle(expression, new(), parameters.CancellationToken);

        var sourceName = expression.Split('.', 2)[0].Trim();
        var source = await _metaModelTypesLocator.ResolveEntitySource(sourceName,
            services.GetRequiredService<IPostTypeRepository>(), parameters.CancellationToken)
            ?? throw new NodeExecuteException(Node, $"QueryLang source '{sourceName}' was not found.");

        input.Payload = result;
        input.Add(new AppEntityReadRequestInfo { Expression = expression, EntityUri = source.EntityUri });
        callback(input);
    }
}

public record AppEntityReadRequestInfo
{
    public required string Expression { get; init; }
    public required SourceUri EntityUri { get; init; }

}
