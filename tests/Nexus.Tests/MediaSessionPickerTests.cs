using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

/// <summary>MED-5: pick = user pick (if alive) > first playing > first; -1 when empty.</summary>
public class MediaSessionPickerTests
{
    private static MediaSessionInfo S(int index, string key, bool playing = false) =>
        new(index, key, playing);

    [Fact]
    public void EmptyOrNull_ReturnsMinusOne()
    {
        Assert.Equal(-1, MediaSessionPicker.Pick(null, null));
        Assert.Equal(-1, MediaSessionPicker.Pick(Array.Empty<MediaSessionInfo>(), "edge"));
    }

    [Fact]
    public void SingleSession_PickedEvenWhenPaused()
    {
        Assert.Equal(0, MediaSessionPicker.Pick(new[] { S(0, "edge") }, null));
    }

    [Fact]
    public void FirstPlaying_WinsOverEarlierPaused()
    {
        var sessions = new[] { S(0, "edge"), S(1, "spotify", playing: true), S(2, "player", playing: true) };
        Assert.Equal(1, MediaSessionPicker.Pick(sessions, null));
    }

    [Fact]
    public void AllPaused_FallsBackToFirst()
    {
        var sessions = new[] { S(0, "edge"), S(1, "spotify") };
        Assert.Equal(0, MediaSessionPicker.Pick(sessions, null));
    }

    [Fact]
    public void UserPick_BeatsPlayingSession()
    {
        var sessions = new[] { S(0, "edge", playing: true), S(1, "spotify") };
        Assert.Equal(1, MediaSessionPicker.Pick(sessions, "spotify"));
    }

    [Fact]
    public void UserPick_MissingKey_FallsThroughToPlaying()
    {
        var sessions = new[] { S(0, "edge", playing: true), S(1, "spotify") };
        Assert.Equal(0, MediaSessionPicker.Pick(sessions, "gone-app"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void BlankUserPick_Ignored(string? pick)
    {
        var sessions = new[] { S(0, "edge"), S(1, "spotify", playing: true) };
        Assert.Equal(1, MediaSessionPicker.Pick(sessions, pick));
    }

    [Fact]
    public void UserPick_IsCaseInsensitive()
    {
        var sessions = new[] { S(0, "MSEdge"), S(1, "Spotify") };
        Assert.Equal(0, MediaSessionPicker.Pick(sessions, "msedge"));
    }

    [Fact]
    public void Pick_ReturnsSessionIndex_NotListPosition()
    {
        // Indices come from the enumeration snapshot; the picker must echo
        // the session's own Index even if the list is not 0-based ordered.
        var sessions = new[] { S(7, "a"), S(3, "b", playing: true) };
        Assert.Equal(3, MediaSessionPicker.Pick(sessions, null));
        Assert.Equal(7, MediaSessionPicker.Pick(sessions, "a"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void ShouldShowSwitcher_OnlyAboveOne(int count, bool expected)
    {
        var sessions = Enumerable.Range(0, count).Select(i => S(i, "k" + i)).ToArray();
        Assert.Equal(expected, MediaSessionPicker.ShouldShowSwitcher(sessions));
    }

    [Fact]
    public void ShouldShowSwitcher_Null_Hidden()
    {
        Assert.False(MediaSessionPicker.ShouldShowSwitcher(null));
    }
}
