using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace ProxyDivert.Services;

/// <summary>
/// Runs the steps of shutdown against one shared time budget. A step still running when the
/// budget is spent is logged by name and abandoned, and every later step is skipped, so the caller
/// can end the process instead of hanging in the tray with no icon. Borrows the logger.
/// </summary>
public sealed class BoundedTeardown
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TimeSpan _budget;
    private readonly ILogger? _logger;

    public BoundedTeardown(TimeSpan budget, ILogger? logger)
    {
        if (budget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(budget));
        _budget = budget;
        _logger = logger;
    }

    /// <summary>True once a step overran the budget; the process should then be ended outright.</summary>
    public bool TimedOut { get; private set; }

    /// <summary>The step that overran, if any.</summary>
    public string? PendingStep { get; private set; }

    /// <summary>
    /// Waits for <paramref name="step"/> within what is left of the budget. The work runs on the
    /// thread pool, so a step whose awaits resume there cannot deadlock against a blocked caller.
    /// Returns false when skipped or timed out. A step that throws is logged and counts as done.
    /// </summary>
    public bool Run(string name, Func<Task> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (TimedOut) return false;

        TimeSpan left = _budget - _clock.Elapsed;
        Task task = left > TimeSpan.Zero ? Task.Run(step) : Task.CompletedTask;
        bool finished;
        try
        {
            finished = left > TimeSpan.Zero && task.Wait(left);
        }
        catch (AggregateException ex)
        {
            _logger?.LogError(ex.InnerException ?? ex, "shutdown step {Step} failed", name);
            return true;
        }

        if (finished) return true;
        TimedOut = true;
        PendingStep = name;
        _logger?.LogWarning("shutdown step {Step} still pending after {Budget}s; ending the process anyway",
            name, _budget.TotalSeconds);
        return false;
    }
}
