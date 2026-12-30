using Fleeto.Web.Services;

namespace Fleeto.Web.Tests;

/// <summary>Live updates never make the reloads of an open page overlap, however slow a reload is.</summary>
public sealed class DebouncedRefreshTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Triggers_while_a_refresh_runs_become_one_refresh_after_it()
    {
        var gate = new Lock();
        var runs = new List<(TaskCompletionSource Started, TaskCompletionSource End)>();
        for (var i = 0; i < 3; i++)
        {
            runs.Add((new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously)));
        }

        var started = 0;
        using var refresh = new DebouncedRefresh(async () =>
        {
            int run;
            lock (gate)
            {
                run = started++;
            }

            runs[run].Started.SetResult();
            await runs[run].End.Task;
        }, TimeSpan.FromMilliseconds(10));

        refresh.Trigger();
        await runs[0].Started.Task.WaitAsync(Limit);
        for (var i = 0; i < 5; i++)
        {
            refresh.Trigger();
            await Task.Delay(30);
        }

        Assert.Equal(1, started);
        runs[0].End.SetResult();
        await runs[1].Started.Task.WaitAsync(Limit);
        runs[1].End.SetResult();
        await Task.Delay(100);
        Assert.Equal(2, started);

        // It still works after that.
        refresh.Trigger();
        await runs[2].Started.Task.WaitAsync(Limit);
        runs[2].End.SetResult();
    }

    [Fact]
    public async Task A_refresh_that_fails_does_not_stop_the_next_one()
    {
        var count = 0;
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var refresh = new DebouncedRefresh(() =>
        {
            if (Interlocked.Increment(ref count) == 1)
            {
                first.SetResult();
                throw new InvalidOperationException("The database did not answer.");
            }

            second.SetResult();
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(10));

        refresh.Trigger();
        await first.Task.WaitAsync(Limit);
        refresh.Trigger();
        await second.Task.WaitAsync(Limit);
    }
}
