namespace Nexus.Core;

/// <summary>
/// Media timeline text and position projection (MED-4). SMTC reports a
/// position anchored at <c>LastUpdatedTime</c> and only raises change
/// events on seek/track boundaries — between them the island used to show
/// a frozen bar and clock. <see cref="ProjectPosition"/> extrapolates the
/// anchor forward at the playback rate while playing, clamped to
/// [0, duration]; paused, unknown-rate, or anchor-less states project to
/// the raw position so the display never invents motion.
/// </summary>
public static class MediaTimeFormatter
{
    /// <summary>"m:ss" under an hour, "h:mm:ss" above; negatives clamp to "0:00".</summary>
    public static string Format(TimeSpan value)
    {
        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        return value.TotalHours >= 1
            ? $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }

    /// <summary>Remaining-time text with the leading minus the card already
    /// shows ("-12:45"); zero/unknown duration renders "-0:00".</summary>
    public static string FormatRemaining(TimeSpan duration, TimeSpan position) =>
        "-" + Format(duration > position ? duration - position : TimeSpan.Zero);

    /// <summary>Bar fill 0..100; unknown duration (live streams) is 0.</summary>
    public static double Percent(TimeSpan position, TimeSpan duration)
    {
        double total = duration.TotalSeconds;
        if (total <= 0)
        {
            return 0;
        }

        return Math.Clamp(100.0 * position.TotalSeconds / total, 0, 100);
    }

    /// <summary>Projects the SMTC anchor to <paramref name="now"/>: while
    /// playing at a positive rate the position advances by elapsed × rate;
    /// anything else (paused, rate unknown/zero, no anchor, clock skew
    /// backwards) returns the raw position. The result is clamped into
    /// [0, duration] when a duration is known.</summary>
    public static TimeSpan ProjectPosition(
        TimeSpan position,
        TimeSpan duration,
        DateTimeOffset? anchorUtc,
        double playbackRate,
        bool isPlaying,
        DateTimeOffset now)
    {
        TimeSpan projected = position;
        if (isPlaying && playbackRate > 0 && anchorUtc is { } anchor)
        {
            TimeSpan elapsed = now - anchor;
            if (elapsed > TimeSpan.Zero)
            {
                projected = position + elapsed * playbackRate;
            }
        }

        if (projected < TimeSpan.Zero)
        {
            projected = TimeSpan.Zero;
        }

        if (duration > TimeSpan.Zero && projected > duration)
        {
            projected = duration;
        }

        return projected;
    }
}

/// <summary>
/// Maps a seek-bar percent (0..100) to an absolute SMTC position (MED-6).
/// The raw percent position is clamped into the session's advertised seek
/// window [minSeek, maxSeek] (live streams often allow only a sub-window);
/// unusable bounds are ignored in favour of [0, duration]. Unknown duration
/// or a NaN percent cannot seek — returns false instead of guessing.
/// </summary>
public static class MediaSeekTarget
{
    public static bool TryCompute(
        TimeSpan duration,
        TimeSpan minSeek,
        TimeSpan maxSeek,
        double percent,
        out TimeSpan target)
    {
        target = TimeSpan.Zero;
        if (duration <= TimeSpan.Zero || double.IsNaN(percent))
        {
            return false;
        }

        double p = Math.Clamp(percent, 0, 100);
        TimeSpan raw = TimeSpan.FromSeconds(duration.TotalSeconds * p / 100.0);
        TimeSpan lo = minSeek > TimeSpan.Zero && minSeek < duration ? minSeek : TimeSpan.Zero;
        TimeSpan hi = maxSeek > lo && maxSeek < duration ? maxSeek : duration;
        target = raw < lo ? lo : raw > hi ? hi : raw;
        return true;
    }
}
