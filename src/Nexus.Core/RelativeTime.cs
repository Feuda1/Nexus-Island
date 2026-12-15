namespace Nexus.Core;

/// <summary>
/// Compact Russian relative-time text for list rows (PER-2): "сейчас",
/// "N минут назад", "N часов назад", "вчера HH:mm", else the absolute "dd.MM HH:mm".
/// Pure: the caller passes both instants, so tests need no clock. Future
/// timestamps (clock moved backwards) clamp to "сейчас" — never negative ages.
/// </summary>
public static class RelativeTime
{
    public static string Format(DateTimeOffset timestamp, DateTimeOffset now)
    {
        TimeSpan age = now - timestamp;
        if (age < TimeSpan.FromMinutes(1))
        {
            return "сейчас";
        }

        if (age < TimeSpan.FromHours(1))
        {
            long minutes = (long)age.TotalMinutes;
            return $"{minutes} {Plural(minutes, "минуту", "минуты", "минут")} назад";
        }

        if (age < TimeSpan.FromDays(1) && timestamp.Date == now.Date)
        {
            long hours = (long)age.TotalHours;
            return $"{hours} {Plural(hours, "час", "часа", "часов")} назад";
        }

        if (timestamp.Date == now.Date.AddDays(-1))
        {
            return $"вчера {timestamp:HH:mm}";
        }

        return $"{timestamp:dd.MM} {timestamp:HH:mm}";
    }

    private static string Plural(long n, string one, string few, string many)
    {
        long mod10 = n % 10;
        long mod100 = n % 100;
        if (mod10 == 1 && mod100 != 11)
        {
            return one;
        }

        if (mod10 is >= 2 and <= 4 && mod100 is not (>= 12 and <= 14))
        {
            return few;
        }

        return many;
    }
}
