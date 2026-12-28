using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Benchmarks.DatabaseQuery;

// Клиент отправляет запросы последовательно. AsyncLocal отсекает SQL фоновых задач Mars.
internal sealed class GridProbe : IAsyncActionFilter, IAsyncResultFilter,
    IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private readonly AsyncLocal<Sample?> _current = new();
    private readonly List<IDisposable> _subscriptions = [];

    internal sealed class Sample(string scenario, bool capture)
    {
        public string Scenario { get; } = scenario;
        public bool Capture { get; } = capture;
        public List<NpgsqlCommand> Commands { get; } = [];
        public int Count;
        public double SqlMs;
        public double ActionMs;
        public double ResultMs;
        public double HttpMs;
        public byte[]? Response;
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RecordCommand(NpgsqlCommand command, double durationMs)
        {
            Count++;
            SqlMs += durationMs;
            if (!Capture) return;

            var copy = new NpgsqlCommand(command.CommandText);
            foreach (NpgsqlParameter parameter in command.Parameters)
                copy.Parameters.Add(parameter.Clone());
            Commands.Add(copy);
        }
    }

    public Sample Pending { get; set; } = null!;

    private readonly Func<Sample, CancellationToken, Task<IActionResult>>? _action;

    public GridProbe(Func<Sample, CancellationToken, Task<IActionResult>>? action = null)
    {
        _action = action;
        _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var sample = Pending;
        _current.Value = sample;
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (_action is null)
                await next();
            else
                context.Result = await _action(sample, context.HttpContext.RequestAborted);
        }
        finally
        {
            sample.ActionMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            _current.Value = null;
        }
    }

    public async Task OnResultExecutionAsync(ResultExecutingContext context, ResultExecutionDelegate next)
    {
        var sample = Pending;
        var start = Stopwatch.GetTimestamp();
        await next();
        sample.ResultMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        sample.Finished.SetResult();
    }

    public void OnNext(DiagnosticListener listener)
    {
        if (listener.Name == "Microsoft.EntityFrameworkCore")
            _subscriptions.Add(listener.Subscribe(this, name => name == RelationalEventId.CommandExecuted.Name));
    }

    public void OnNext(KeyValuePair<string, object?> entry)
    {
        if (_current.Value is { } sample && entry.Value is CommandExecutedEventData { Command: NpgsqlCommand command } data)
            sample.RecordCommand(command, data.Duration.TotalMilliseconds);
    }

    public void OnCompleted() { }
    public void OnError(Exception error) => throw error;
    public void Dispose()
    {
        foreach (var subscription in _subscriptions) subscription.Dispose();
    }
}
