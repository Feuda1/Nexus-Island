using System.IO;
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
        double PlaybackRate = 0);

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;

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
            _session = _manager?.GetCurrentSession();
            if (_session is not null)
            {
                _session.PlaybackInfoChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
                _session.MediaPropertiesChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
                _session.TimelinePropertiesChanged += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch { /* keep previous session */ }
    }

    public async Task<MediaState> GetStateAsync()
    {
        var empty = new MediaState(false, false, string.Empty, string.Empty, null, TimeSpan.Zero, TimeSpan.Zero);
        if (_session is null)
        {
            await RefreshSessionAsync();
            if (_session is null) return empty;
        }

        try
        {
            var props = await _session.TryGetMediaPropertiesAsync();
            var playback = _session.GetPlaybackInfo();
            var timeline = _session.GetTimelineProperties();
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
                SourceAppId: _session.SourceAppUserModelId ?? string.Empty,
                PositionUpdatedAt: anchor,
                PlaybackRate: rate);
        }
        catch
        {
            return empty;
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try { if (_session is not null) await _session.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        try { if (_session is not null) await _session.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        try { if (_session is not null) await _session.TrySkipPreviousAsync(); } catch { }
    }

    public void Dispose()
    {
        // Session objects are WinRT references — dropping them is enough.
        _session = null;
        _manager = null;
    }
}
