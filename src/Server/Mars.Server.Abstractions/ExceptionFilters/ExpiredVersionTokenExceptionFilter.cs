using System.Text.Json;
using Mars.Contracts.Common;
using Mars.Core.Exceptions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Mars.Server.Abstractions.ExceptionFilters;

public sealed class ExpiredVersionTokenExceptionFilter : ExceptionFilterAttribute
{
    public const int Status460ConcurrencyTokenException = 460;

    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not ExpiredVersionTokenException ex) return;

        //var response = new
        //{
        //    Title = ex.Message,
        //    Status = Status460ConcurrencyTokenException,
        //    Detail = context.Exception.InnerException?.Message ?? "",
        //};
        var response = UserActionResult.Exception(ex);

        context.Result = new ContentResult()
        {
            StatusCode = Status460ConcurrencyTokenException,
            ContentType = "application/json",
            Content = JsonSerializer.Serialize(response)
        };
        context.ExceptionHandled = true;
    }
}
