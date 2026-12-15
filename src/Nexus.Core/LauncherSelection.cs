namespace Nexus.Core;

/// <summary>
/// LAU-3: pure selection-index arithmetic for the launcher results list.
/// The shell owns the keyboard and the highlight; this decides where the
/// selection lands so it stays unit-testable without UI. No wrap-around:
/// arrows stop at both ends (the end row stays reachable, never surprises
/// by cycling to the far side).
/// </summary>
public static class LauncherSelection
{
    /// <summary>Clamps a (possibly stale) index into a list of
    /// <paramref name="count"/> rows; an empty list yields 0 ("no row").</summary>
    public static int Clamp(int index, int count) =>
        count <= 0 ? 0 : Math.Clamp(index, 0, count - 1);

    /// <summary>Moves the selection by <paramref name="delta"/> rows (typically
    /// ±1 from ↑/↓), clamped to the list bounds. Empty list stays 0.
    /// Arithmetic in long: a stale int.MaxValue index must clamp, not wrap.</summary>
    public static int Move(int index, int delta, int count) =>
        Clamp((int)Math.Clamp((long)index + delta, int.MinValue, (long)int.MaxValue), count);
}
