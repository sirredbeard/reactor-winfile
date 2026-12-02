using Microsoft.Extensions.Time.Testing;
using WinFile.Core;
using Xunit;

namespace WinFile.UnitTests;

// The debouncer runs on a fake clock, so the settle boundary is exact:
// no sleeping, no racing a loaded test runner.
public class DebouncerTests
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(400);

    [Fact]
    public void BurstSettlesIntoExactlyOneCallback()
    {
        var clock = new FakeTimeProvider();
        var count = 0;
        using var debouncer = new ChangeDebouncer(Interval, () => count++, clock);

        // A burst, each signal restarting the countdown.
        for (var i = 0; i < 8; i++)
        {
            debouncer.Signal();
            clock.Advance(TimeSpan.FromMilliseconds(100));
        }
        Assert.Equal(0, count);

        // The full interval has not elapsed since the last signal.
        clock.Advance(TimeSpan.FromMilliseconds(299));
        Assert.Equal(0, count);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, count);

        // And it does not fire again on its own.
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(1, count);
    }

    [Fact]
    public void ASecondBurstFiresASecondCallback()
    {
        var clock = new FakeTimeProvider();
        var count = 0;
        using var debouncer = new ChangeDebouncer(Interval, () => count++, clock);

        debouncer.Signal();
        clock.Advance(Interval);
        Assert.Equal(1, count);

        debouncer.Signal();
        clock.Advance(Interval);
        Assert.Equal(2, count);
    }

    [Fact]
    public void DisposeCancelsAPendingCallback()
    {
        var clock = new FakeTimeProvider();
        var count = 0;
        var debouncer = new ChangeDebouncer(Interval, () => count++, clock);
        debouncer.Signal();
        debouncer.Dispose();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(0, count);
    }
}
