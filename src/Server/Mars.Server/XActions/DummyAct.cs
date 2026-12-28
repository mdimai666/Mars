using Mars.Data.Repositories;
using Mars.Server.Abstractions.Services;
using Mars.XActions.Contracts;
using Microsoft.Extensions.Logging;

namespace Mars.Server.XActions;

#if DEBUG
public class DummyAct(CmsStatisticsRepository statistics) : IAct
{
    public const string CommandId = "mars.debug.dummy";

    public async Task<XActResult> Execute(IActContext context, CancellationToken cancellationToken)
    {
        var logger = MarsLogger.GetStaticLogger<DummyAct>();

        int count = await statistics.CountPosts(null, cancellationToken);

        var message = $"act executed. Post count = {count}";

        logger.LogWarning(message);

        return XActResult.ToastSuccess(message)
            .WithNavigate("/dev")
            .WithEvent("dummy-act-executed");
    }
}

#endif
