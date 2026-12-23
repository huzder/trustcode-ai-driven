using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using WebApi.Controllers;

namespace WebApi.Tests;

public sealed class MembershipWriteGateFilter(MembershipWriteGate gate) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.Controller is EnrollmentsController && HttpMethods.IsPost(context.HttpContext.Request.Method))
        {
            await gate.EnterAsync(context.HttpContext.RequestAborted);
        }

        await next();
    }
}

public sealed class MembershipWriteGate(bool enabled)
{
    private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrivals;

    public Task EnterAsync(CancellationToken ct)
    {
        if (!enabled)
        {
            return Task.CompletedTask;
        }

        if (Interlocked.Increment(ref _arrivals) == 2)
        {
            _ready.TrySetResult(true);
        }

        return _ready.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
    }
}
