namespace Nexus.Core;

/// <summary>
/// MED-5: one media session as the shell sees it — identity (index into the
/// manager's session list) plus the facts the picker needs. Key is the
/// SourceAppUserModelId, which is unique per session in practice (one SMTC
/// session per app); the index is the tie-breaker of last resort.
/// </summary>
public sealed record MediaSessionInfo(int Index, string Key, bool IsPlaying);

/// <summary>
/// MED-5: which session the media card controls. CONTRACT: the shell builds
/// infos with Index == list position (MediaService enumeration order), and
/// uses the returned value as a list position — keep the two in lockstep.
/// Pure decision:
///  1. An explicit user pick wins while that session still exists — the
///     picker must never yank the card away mid-interaction.
///  2. Otherwise the first PLAYING session (something is actually audible —
///     that is what the user wants to control), falling back to the first
///     session when everything is paused.
///  3. No sessions → -1.
/// "Playing" comes from the shell's own playback-status read; index order
/// is GetSessions() order, stable within one enumeration snapshot.
/// </summary>
public static class MediaSessionPicker
{
    public static int Pick(IReadOnlyList<MediaSessionInfo>? sessions, string? userPickedKey)
    {
        if (sessions is null || sessions.Count == 0)
        {
            return -1;
        }

        if (!string.IsNullOrEmpty(userPickedKey))
        {
            foreach (var s in sessions)
            {
                if (s is not null && string.Equals(s.Key, userPickedKey, StringComparison.OrdinalIgnoreCase))
                {
                    return s.Index;
                }
            }
        }

        foreach (var s in sessions)
        {
            if (s is not null && s.IsPlaying)
            {
                return s.Index;
            }
        }

        foreach (var s in sessions)
        {
            if (s is not null)
            {
                return s.Index;
            }
        }

        return -1; // list of nulls only — nothing selectable
    }

    /// <summary>True when the picker must show its chips: more than one session.</summary>
    public static bool ShouldShowSwitcher(IReadOnlyList<MediaSessionInfo>? sessions) =>
        sessions is not null && sessions.Count > 1;
}
