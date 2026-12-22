using System.Collections.Concurrent;
using System.Diagnostics;
using Arkimentum.AppMonitor.Tray.Infrastructure;
using Xunit;

namespace Arkimentum.AppMonitor.Tests;

/// <summary>
/// The tray's exit: the UI thread waits for the host to stop, so nothing in that stop may wait for the UI thread, and the
/// wait itself has an end. A tray that hangs here keeps the session without a working agent.
/// </summary>
public class TrayShutdownTests
{
    /// <summary>A UI thread by its two traits: one thread owns it, and what is posted runs only when that thread pumps.</summary>
    private sealed class FakeUi
    {
        private readonly int _thread = Environment.CurrentManagedThreadId;
        private readonly ConcurrentQueue<Action> _queue = new();
        public bool OnUiThread() => Environment.CurrentManagedThreadId == _thread;
        public void Post(Action action) => _queue.Enqueue(action);
        public int Queued => _queue.Count;
        public void Pump() { while (_queue.TryDequeue(out var action)) action(); }
    }

    [Fact]
    public void A_stop_that_requests_the_teardown_ends_while_the_ui_thread_waits_for_it()
    {
        var ui = new FakeUi();
        var runs = 0;
        var teardown = new UiTeardown(() => runs++, ui.OnUiThread, ui.Post);

        // The UI thread is blocked in Run for the whole stop: nothing posted can run meanwhile.
        var ended = BoundedStop.Run(async () =>
        {
            await Task.Delay(1).ConfigureAwait(false);
            teardown.Request();
        }, TimeSpan.FromSeconds(30), out var error);

        Assert.True(ended);
        Assert.Null(error);
        Assert.Equal(0, runs);
        ui.Pump();
        Assert.Equal(1, runs);
    }

    [Fact]
    public void Taken_down_before_the_stop_nothing_is_left_to_post()
    {
        var ui = new FakeUi();
        var runs = 0;
        var teardown = new UiTeardown(() => runs++, ui.OnUiThread, ui.Post);

        teardown.Run();
        Assert.True(BoundedStop.Run(() => { teardown.Request(); return Task.CompletedTask; }, TimeSpan.FromSeconds(30), out _));
        teardown.Run();

        Assert.Equal(1, runs);
        Assert.Equal(0, ui.Queued);
    }

    [Fact]
    public void A_request_on_the_ui_thread_takes_down_at_once()
    {
        var ui = new FakeUi();
        var runs = 0;
        new UiTeardown(() => runs++, ui.OnUiThread, ui.Post).Request();
        Assert.Equal(1, runs);
        Assert.Equal(0, ui.Queued);
    }

    [Fact]
    public void A_stop_that_never_ends_is_given_up_after_the_limit()
    {
        var never = new TaskCompletionSource();
        var clock = Stopwatch.StartNew();
        Assert.False(BoundedStop.Run(() => never.Task, TimeSpan.FromMilliseconds(200), out var error));
        Assert.Null(error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20));
        never.SetResult();
    }

    [Fact]
    public void A_stop_that_blocks_its_own_thread_is_given_up_too()
    {
        using var release = new ManualResetEventSlim();
        Assert.False(BoundedStop.Run(() => { release.Wait(); return Task.CompletedTask; }, TimeSpan.FromMilliseconds(200), out _));
        release.Set();
    }

    [Fact]
    public void A_failed_stop_has_ended_and_says_why()
    {
        Assert.True(BoundedStop.Run(() => throw new InvalidOperationException("no"), TimeSpan.FromSeconds(30), out var error));
        Assert.Equal("no", Assert.IsType<InvalidOperationException>(error).Message);
    }

    [Fact]
    public async Task Running_work_is_waited_for_and_its_failure_is_not_the_waits()
    {
        var work = new RunningWork();
        Assert.True(await work.WaitAsync(TimeSpan.FromSeconds(30)));

        var gate = new TaskCompletionSource<int>();
        var good = work.Run(() => gate.Task, CancellationToken.None);
        var bad = work.Run<int>(async () => { await gate.Task; throw new InvalidOperationException("no"); }, CancellationToken.None);
        Assert.False(await work.WaitAsync(TimeSpan.FromMilliseconds(100)));

        gate.SetResult(7);
        Assert.True(await work.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(7, await good);
        await Assert.ThrowsAsync<InvalidOperationException>(() => bad);
    }

    [Fact]
    public async Task Work_that_is_cancelled_has_ended()
    {
        var work = new RunningWork();
        using var cts = new CancellationTokenSource();
        var task = work.Run(async () => { await Task.Delay(Timeout.Infinite, cts.Token); return 0; }, cts.Token);
        await cts.CancelAsync();
        Assert.True(await work.WaitAsync(TimeSpan.FromSeconds(30)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
