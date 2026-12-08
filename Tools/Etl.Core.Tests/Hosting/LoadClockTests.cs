using Etl.Core.Hosting;

namespace Etl.Core.Tests.Hosting;

public class LoadClockTests
{
    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public void UtcNowToMillisecond_DropsSubMillisecondTicks()
    {
        // 1_234_567 ticks is 123.4567 ms past the whole second: the .4567 ms must be dropped, leaving 123 ms.
        var instant = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero).AddTicks(1_234_567);

        var result = LoadClock.UtcNowToMillisecond(new FixedClock(instant));

        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, 123, DateTimeKind.Utc), result);
        Assert.Equal(DateTimeKind.Utc, result.Kind);
    }

    [Fact]
    public void UtcNowToMillisecond_LeavesAnAlreadyWholeMillisecondUnchanged()
    {
        var instant = new DateTimeOffset(2026, 3, 4, 5, 6, 7, 999, TimeSpan.Zero);

        Assert.Equal(instant.UtcDateTime, LoadClock.UtcNowToMillisecond(new FixedClock(instant)));
    }
}
