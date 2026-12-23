using Xunit;

namespace Bevel.Pal.Windows.Tests;

/// <summary>Serialize against the live file-stack tests: they share the STA worker and CallTimeout.</summary>
[CollectionDefinition("WindowsShellSta", DisableParallelization = true)]
public class WindowsShellStaCollection;

[Collection("WindowsShellSta")]
public class WindowsShellStaThreadTests
{
    [Fact]
    public async Task Cancelled_token_completes_canceled_without_running_work()
    {
        if (!OperatingSystem.IsWindows()) return;

        var ran = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var task = WindowsShellStaThread.Instance.Run(() => Interlocked.Increment(ref ran), cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
        Assert.Equal(0, ran);
    }

    [Fact]
    public async Task Timeout_retires_the_STA_so_later_work_is_not_queued_behind_the_stall()
    {
        if (!OperatingSystem.IsWindows()) return;

        var previous = WindowsShellStaThread.CallTimeout;
        WindowsShellStaThread.CallTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var hung = WindowsShellStaThread.Instance;
            var stall = hung.Run(() => Thread.Sleep(2_000));
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => stall);
            Assert.Contains("retired", ex.Message, StringComparison.OrdinalIgnoreCase);

            var replacement = WindowsShellStaThread.Instance;
            Assert.NotSame(hung, replacement);

            var n = await replacement.Run(() => 7);
            Assert.Equal(7, n);

            // The hung thread exits once its call returns, instead of idling for ever.
            for (int i = 0; hung.IsRunning && i < 100; i++) await Task.Delay(100);
            Assert.False(hung.IsRunning);
        }
        finally
        {
            WindowsShellStaThread.CallTimeout = previous;
        }
    }

    [Fact]
    public async Task Work_queued_behind_a_hung_call_still_runs_on_the_one_replacement()
    {
        if (!OperatingSystem.IsWindows()) return;

        var previous = WindowsShellStaThread.CallTimeout;
        WindowsShellStaThread.CallTimeout = TimeSpan.FromMilliseconds(500);
        try
        {
            var hung = WindowsShellStaThread.Instance;
            var stall = hung.Run(() => Thread.Sleep(3_000));
            var waiting = Enumerable.Range(0, 5).Select(_ => hung.Run(() => Environment.CurrentManagedThreadId)).ToArray();

            await Assert.ThrowsAsync<TimeoutException>(() => stall);
            Assert.Single((await Task.WhenAll(waiting)).Distinct());
            // A caller that still holds the old thread is sent to the new one.
            Assert.Equal(waiting[0].Result, await hung.Run(() => Environment.CurrentManagedThreadId));
        }
        finally { WindowsShellStaThread.CallTimeout = previous; }
    }

    [Fact]
    public async Task A_call_that_waits_on_the_user_has_no_time_limit_and_blocks_nobody()
    {
        if (!OperatingSystem.IsWindows()) return;

        var previous = WindowsShellStaThread.CallTimeout;
        WindowsShellStaThread.CallTimeout = TimeSpan.FromMilliseconds(500);
        using var answered = new ManualResetEventSlim();
        try
        {
            var apartment = ApartmentState.Unknown;
            var prompt = WindowsShellStaThread.RunAlone(() =>
            {
                apartment = Thread.CurrentThread.GetApartmentState();
                answered.Wait();
            });
            Assert.Equal(7, await WindowsShellStaThread.Instance.Run(() => 7));
            await Task.Delay(1_000);
            Assert.False(prompt.IsCompleted);
            answered.Set();
            await prompt;
            Assert.Equal(ApartmentState.STA, apartment);
        }
        finally { answered.Set(); WindowsShellStaThread.CallTimeout = previous; }
    }
}
