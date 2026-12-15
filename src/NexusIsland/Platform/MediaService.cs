using System.IO;
using Nexus.Core;
using Windows.Media.Control;

namespace NexusIsland.Platform;

/// <summary>
/// Windows System Media Transport Controls (SMTC) bridge.
/// Reports whichever app currently owns a media session (browser, Spotify, player…)
/// and forwards transport commands. All calls are fire-and-forget safe: failures
/// simply leave the session empty instead of crashing the island.
/// </summary>
internal sealed class MediaService : IDisposable
{
    public sealed record MediaState(
        bool IsAvailable,
        bool IsPlaying,
        string Title,
        string Artist,
        byte[]? AlbumArtPng,
        TimeSpan Position,
        TimeSpan Duration,
        // MED-3: session owner app id (SourceAppUserModelId), formatted by
        // the shell via the Core sanitizer. Empty when unknown.
        string SourceAppId = "",
        // MED-4: SMTC position anchor — Position is the position AT
        // PositionUpdatedAt; the shell extrapolates from there while
        // playing. Null/0 when the session reports no timeline.
        DateTimeOffset? PositionUpdatedAt = null,
        double PlaybackRate = 0,
        // MED-5: enumeration snapshot for the session switcher chips;
        // SelectedSessionIndex indexes into it (-1 when none selected).
        IReadOnlyList<MediaSessionInfo>? Sessions = null,
        int SelectedSessionIndex = -1);

    private GlobalSystemMediaTransportControlsSessionManager? _manager;

    // MED-5 (review): enumeration + selection published as ONE immutable
    // snapshot swapped atomically — readers never see list/selection from
    // different enumerations (torn-state defect). All mutations under
    // _sessionGate; _subscribed and _userPickedKey live under the same gate.
    private sealed record SessionSnapshot(
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> List,
        IReadOnlyList<MediaSessionInfo> Infos,
        GlobalSystemMediaTransportControlsSession? Selected,
        int SelectedIndex);

    private static readonly SessionSnapshot EmptySnapshot = new(
        Array.Empty<GlobalSystemMediaTransportControlsSession>(),
        Array.Empty<MediaSessionInfo>(), null, -1);

    private volatile SessionSnapshot _snapshot = EmptySnapshot;
    private readonly object _sessionGate = new();
    private readonly HashSet<GlobalSystemMediaTransportControlsSession> _subscribed = new();
    private string? _userPickedKey;

    /// <summary>Raised on the thread-pool; subscribers must marshal to UI.</summary>
    public event EventHandler? Changed;

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => { _ = RefreshSessionAsync(); Changed?.Invoke(this, EventArgs.Empty); };
            await RefreshSessionAsync();
        }
        catch
        {
            // SMTC unavailable (old Windows / service down) — media card stays hidden.
        }
    }

    private async Task RefreshSessionAsync()
    {
        try
        {
            // MED-5: enumerate ALL sessions; the Core picker decides which
            // one the card controls (user pick > playing > first). Falls
            // back to GetCurrentSession when enumeration is unavailable.
            // Everything is built into locals first and committed as one
            // snapshot at the end — a mid-build failure cannot desynchronize
            // the list from the selection (review defect #4).
            var manager = _manager;
            if (manager is null)
            {
                return;
            }

            var list = manager.GetSessions() ?? Array.Empty<GlobalSystemMediaTransportControlsSession>();
            var infos = new List<MediaSessionInfo>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var s = list[i];
                bool playing = false;
                string key = string.Empty;
                try
                {
                    playing = s.GetPlaybackInfo()?.PlaybackStatus
                        == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    key = s.SourceAppUserModelId ?? string.Empty;
                }
                catch { /* session died mid-enumeration: keep it, unplaying */ }

                infos.Add(new MediaSessionInfo(i, key, playing));
            }

            lock (_sessionGate)
            {
                // Prune dead sessions from the subscription set (review #5):
                // dropped WinRT references stop firing and stop leaking.
                _subscribed.IntersectWith(list);
                foreach (var s in list)
                {
                    SubscribeOnceLocked(s);
                }

                // A vanished pick must not resurrect later when the app
                // returns with the same key. Only a NON-EMPTY enumeration
                // proves vanishing — a transient empty list (SMTC restart)
                // keeps the pick alive (review minor).
                if (infos.Count > 0
                    && _userPickedKey is not null
                    && infos.All(info => !string.Equals(info.Key, _userPickedKey, StringComparison.OrdinalIgnoreCase)))
                {
                    _userPickedKey = null;
                }

                int pick = MediaSessionPicker.Pick(infos, _userPickedKey);
                var selected = pick >= 0 && pick < list.Count ? list[pick] : manager.GetCurrentSession();
                int selectedIndex = selected is null ? -1 : IndexOf(list, selected);
                _snapshot = new SessionSnapshot(list, infos, selected, selectedIndex);
            }
        }
        catch { /* keep previous snapshot wholesale */ }

        await Task.CompletedTask;
    }

    private static int IndexOf(
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> list,
        GlobalSystemMediaTransportControlsSession session)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], session))
            {
                return i;
            }
        }

        return -1;
    }

    // Caller holds _sessionGate.
    private void SubscribeOnceLocked(GlobalSystemMediaTransportControlsSession session)
    {
        if (!_subscribed.Add(session))
        {
            return;
        }

        session.PlaybackInfoChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        session.MediaPropertiesChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        session.TimelinePropertiesChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>MED-5: user tapped a session chip — control that session from
    /// now on (until it vanishes). Identity is the session KEY, not a list
    /// position: a chip rendered from an older snapshot can never select the
    /// wrong app after re-enumeration (review defect #2). Answered via
    /// Changed → GetStateAsync.</summary>
    public Task SelectSessionByKeyAsync(string? key)
    {
        bool changed = false;
        try
        {
            if (!string.IsNullOrEmpty(key))
            {
                lock (_sessionGate)
                {
                    var snap = _snapshot;
                    for (int i = 0; i < snap.List.Count; i++)
                    {
                        var candidate = snap.List[i].SourceAppUserModelId ?? string.Empty;
                        if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                        {
                            _userPickedKey = snap.Infos[i].Key;
                            _snapshot = snap with { Selected = snap.List[i], SelectedIndex = i };
                            changed = true;
                            break;
                        }
                    }
                }
            }
        }
        catch { /* keep current selection */ }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return Task.CompletedTask;
    }

    public async Task<MediaState> GetStateAsync()
    {
        var snap = _snapshot;
        if (snap.Selected is null)
        {
            await RefreshSessionAsync();
            snap = _snapshot;
        }

        // Empty states still carry the enumeration (review defect #6): the
        // switcher must survive a broken selected session so the user can
        // pick a healthy one.
        var empty = new MediaState(
            false, false, string.Empty, string.Empty, null, TimeSpan.Zero, TimeSpan.Zero,
            Sessions: snap.Infos, SelectedSessionIndex: snap.SelectedIndex);
        var session = snap.Selected;
        if (session is null) return empty;

        try
        {
            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            bool playing = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            byte[]? art = null;
            try
            {
                var thumb = props?.Thumbnail;
                if (thumb is not null)
                {
                    using var stream = await thumb.OpenReadAsync();
                    using var ms = new MemoryStream();
                    using var copyStream = stream.AsStreamForRead();
                    await copyStream.CopyToAsync(ms);
                    art = ms.ToArray();
                }
            }
            catch { art = null; }

            var position = timeline is null ? TimeSpan.Zero : timeline.Position;
            var duration = timeline is null ? TimeSpan.Zero : timeline.EndTime - timeline.StartTime;
            // MED-4: anchor + rate for shell-side position projection.
            // WinRT projects LastUpdatedTime to DateTimeOffset (UTC);
            // default (MinValue) means the session never anchored a position.
            DateTimeOffset? anchor = timeline?.LastUpdatedTime is { } updated && updated != default
                ? updated.ToUniversalTime()
                : null;
            double rate = playback?.PlaybackRate ?? 0;
            return new MediaState(
                IsAvailable: true,
                IsPlaying: playing,
                Title: props?.Title ?? string.Empty,
                Artist: props?.Artist ?? string.Empty,
                AlbumArtPng: art,
                Position: position,
                Duration: duration,
                SourceAppId: session.SourceAppUserModelId ?? string.Empty,
                PositionUpdatedAt: anchor,
                PlaybackRate: rate,
                Sessions: snap.Infos,
                SelectedSessionIndex: snap.SelectedIndex);
        }
        catch
        {
            return empty;
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try { if (_snapshot.Selected is { } s) await s.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        try { if (_snapshot.Selected is { } s) await s.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        try { if (_snapshot.Selected is { } s) await s.TrySkipPreviousAsync(); } catch { }
    }

    public void Dispose()
    {
        // Session objects are WinRT references — dropping them is enough.
        _manager = null;
        lock (_sessionGate)
        {
            _subscribed.Clear();
            _userPickedKey = null;
            _snapshot = EmptySnapshot;
        }
    }
}
