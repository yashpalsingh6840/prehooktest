namespace Etl.Core.Hosting;

/// <summary>
/// Reads the run's start instant from an injected clock, truncated to whole milliseconds. SSIS stores
/// its run start at millisecond precision, so every generated run truncates the same way; this type
/// is the single place that rule lives.
/// </summary>
public static class LoadClock
{
    /// <summary>The current UTC instant from <paramref name="timeProvider"/>, with any sub-millisecond
    /// ticks dropped. The result is always <see cref="DateTimeKind.Utc"/>.</summary>
    public static DateTime UtcNowToMillisecond(TimeProvider timeProvider)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - (now.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);
    }
}
