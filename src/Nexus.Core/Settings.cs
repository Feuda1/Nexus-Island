using System.IO;

namespace Nexus.Core;

/// <summary>
/// User settings persisted as JSON in %APPDATA%\NexusIsland\settings.json.
/// Pure data + clamping rules so it stays unit-testable without the shell.
/// </summary>
public sealed class IslandSettings
{
    public IslandTheme Theme { get; set; } = IslandTheme.Auto;

    /// <summary>0.55 .. 1.0 — opacity of the island surface.</summary>
    public double Opacity { get; set; } = 0.96;

    /// <summary>0.85 .. 1.30 — global island size multiplier.</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>Pixels from the top edge of the work area.</summary>
    public int TopOffset { get; set; } = 10;

    /// <summary>Index into the enumerated monitors; 0 = primary.</summary>
    public int MonitorIndex { get; set; }

    /// <summary>PLACEMENT-1: opt-in — the island follows the monitor of the
    /// active (foreground) window, falling back to the cursor's monitor,
    /// then to <see cref="MonitorIndex"/>. Off = fixed manual monitor.</summary>
    public bool FollowActiveMonitor { get; set; }

    public bool DoNotDisturb { get; set; }
    public bool FocusMode { get; set; }
    public bool AutoStart { get; set; }
    public bool ClipboardHistoryEnabled { get; set; } = true;
    public bool ClipboardRetentionDays { get; set; } = true;
    public int ClipboardRetentionDaysCount { get; set; } = 30;
    public bool HideOnFullscreen { get; set; } = true;
    public bool ShowTrayIcon { get; set; } = true;

    /// <summary>CPU % above which a (throttled) warning notification is raised. 0 = off.</summary>
    public double CpuWarningThreshold { get; set; } = 92;

    /// <summary>GAM-3: minimum fullscreen session length (minutes) for the
    /// session-summary notification on exit. 0 = off.</summary>
    public int GamingSessionSummaryMinutes { get; set; } = 10;

    /// <summary>AUTO-2: suppress notification popups while a fullscreen app
    /// runs (third DND source next to the manual toggle and the schedule).
    /// The manual flag, tray checkbox and schedule keep their own meaning.</summary>
    public bool DndDuringFullscreen { get; set; } = true;

    public List<string> PinnedAppIds { get; set; } = new();

    /// <summary>Launcher launch history (LAU-2): id + count + last-launch
    /// stamp per app, sanitized via LauncherRecents (cap/clamp/dedup).
    /// Separate from explicit pins — launching no longer forces a pin.</summary>
    public List<LauncherRecent> LauncherRecentsList { get; set; } = new();

    /// <summary>CUST-2: sub-island pages whose nav tabs are hidden
    /// (sanitized via PageTabs.SanitizeHidden; Home/Settings never hide).</summary>
    public List<string> HiddenPageNames { get; set; } = new();

    /// <summary>Ids of isolated modules (MOD-2) the user disabled in settings; not auto-started.</summary>
    public List<string> DisabledIsolatedModules { get; set; } = new();

    /// <summary>
    /// AI endpoint root (AI-1). Secret-free by design: the API key lives in DPAPI
    /// storage (Platform SecretStore), never in settings.json.
    /// </summary>
    public string AiBaseUrl { get; set; } = AiChatConfig.DefaultBaseUrl;

    /// <summary>AI model id (AI-1).</summary>
    public string AiModel { get; set; } = AiChatConfig.DefaultModel;

    /// <summary>
    /// DEV-7: user-chosen repository folder for the Dev panel. Empty =
    /// auto-discover (env / exe walk-up / default checkout). Sanitized
    /// through <see cref="DevProjectPathRule.Sanitize"/>: absolute paths
    /// only, normalized, drive root rejected — anything else becomes empty
    /// (auto-discover) instead of breaking the panel.
    /// </summary>
    public string DevProjectPath { get; set; } = string.Empty;

    /// <summary>AI system-prompt preset id (AI-3); unknown ids sanitize to the default preset.</summary>
    public string AiPresetId { get; set; } = AiPresets.DefaultId;

    /// <summary>Remember the AI dialog across asks/restarts (AI-3). Default on.</summary>
    public bool AiHistoryEnabled { get; set; } = true;

    /// <summary>Update channel (UPD-1): which manifest.json the updater follows.</summary>
    public UpdateChannel UpdateChannel { get; set; } = UpdateChannel.Stable;

    /// <summary>Silent update check at startup (UPD-2), at most every
    /// <see cref="UpdateCheckPolicy.Interval"/>. Default ON (announce-only:
    /// never downloads or applies anything by itself).</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>Unix time of the last update-check attempt (UPD-2);
    /// 0 = never. Sanitized to [0, 2100-01-01].</summary>
    public long LastUpdateCheckUnixSeconds { get; set; }

    /// <summary>Auto-restart crashed isolated modules with backoff (MOD-3). Default on.</summary>
    public bool AutoRestartIsolatedModules { get; set; } = true;

    /// <summary>Pomodoro durations in minutes (WRK-2); clamped to 1..240 on sanitize.</summary>
    public int PomodoroWorkMinutes { get; set; } = 25;
    public int PomodoroShortBreakMinutes { get; set; } = 5;
    public int PomodoroLongBreakMinutes { get; set; } = 15;

    /// <summary>Lifetime completed work sessions (WRK-3); clamped on sanitize.</summary>
    public int PomodoroTotalWorkSessions { get; set; }

    /// <summary>Lifetime focus minutes from completed work sessions (WRK-3).</summary>
    public int PomodoroTotalFocusMinutes { get; set; }

    /// <summary>Accent color preset id (CUST-1); unknown ids sanitize to the default.</summary>
    public string AccentPresetId { get; set; } = AccentPresets.DefaultId;

    /// <summary>Scheduled Do-Not-Disturb window (AUTO-1), minutes of day 0..1439.
    /// Default off; when on, notifications stay silent inside the window even
    /// if the manual DoNotDisturb toggle is off.</summary>
    public bool DndScheduleEnabled { get; set; }
    public int DndStartMinutes { get; set; } = DndSchedule.DefaultStartMinutes;
    public int DndEndMinutes { get; set; } = DndSchedule.DefaultEndMinutes;

    /// <summary>Returns a copy with every value forced into its valid range.</summary>
    public IslandSettings Sanitized()
    {
        return new IslandSettings
        {
            Theme = Theme,
            Opacity = Math.Clamp(Opacity, 0.55, 1.0),
            Scale = Math.Clamp(Scale, 0.85, 1.30),
            TopOffset = Math.Clamp(TopOffset, 0, 120),
            MonitorIndex = Math.Max(0, MonitorIndex),
            FollowActiveMonitor = FollowActiveMonitor,
            DoNotDisturb = DoNotDisturb,
            FocusMode = FocusMode,
            AutoStart = AutoStart,
            ClipboardHistoryEnabled = ClipboardHistoryEnabled,
            ClipboardRetentionDays = ClipboardRetentionDays,
            ClipboardRetentionDaysCount = Math.Clamp(ClipboardRetentionDaysCount, 1, 365),
            HideOnFullscreen = HideOnFullscreen,
            DndDuringFullscreen = DndDuringFullscreen,
            ShowTrayIcon = ShowTrayIcon,
            CpuWarningThreshold = Math.Clamp(CpuWarningThreshold, 0, 100),
            GamingSessionSummaryMinutes = Math.Clamp(GamingSessionSummaryMinutes, 0, 480),
            PinnedAppIds = PinnedAppIds?.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList() ?? new(),
            LauncherRecentsList = LauncherRecents.Sanitize(LauncherRecentsList).ToList(),
            HiddenPageNames = PageTabs.SanitizeHidden(HiddenPageNames),
            DisabledIsolatedModules = DisabledIsolatedModules?.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().ToList() ?? new(),
            AiBaseUrl = SanitizedAiBaseUrl(),
            AiModel = string.IsNullOrWhiteSpace(AiModel) ? AiChatConfig.DefaultModel : AiModel.Trim(),
            DevProjectPath = DevProjectPathRule.Sanitize(DevProjectPath),
            AiPresetId = AiPresets.ById(AiPresetId).Id,
            AccentPresetId = AccentPresets.ById(AccentPresetId).Id,
            AiHistoryEnabled = AiHistoryEnabled,
            UpdateChannel = Enum.IsDefined(UpdateChannel) ? UpdateChannel : UpdateChannel.Stable,
            AutoCheckUpdates = AutoCheckUpdates,
            LastUpdateCheckUnixSeconds = Math.Clamp(LastUpdateCheckUnixSeconds, 0, 4102444800L),
            AutoRestartIsolatedModules = AutoRestartIsolatedModules,
            PomodoroWorkMinutes = Math.Clamp(PomodoroWorkMinutes, 1, 240),
            PomodoroShortBreakMinutes = Math.Clamp(PomodoroShortBreakMinutes, 1, 240),
            PomodoroLongBreakMinutes = Math.Clamp(PomodoroLongBreakMinutes, 1, 240),
            PomodoroTotalWorkSessions = PomodoroStats.ClampSessions(PomodoroTotalWorkSessions),
            PomodoroTotalFocusMinutes = PomodoroStats.ClampMinutes(PomodoroTotalFocusMinutes),
            DndScheduleEnabled = DndScheduleEnabled,
            DndStartMinutes = Math.Clamp(DndStartMinutes, 0, DndSchedule.MinutesPerDay - 1),
            DndEndMinutes = Math.Clamp(DndEndMinutes, 0, DndSchedule.MinutesPerDay - 1),
        };
    }

    /// <summary>Invalid/blank AI base URL falls back to the default instead of failing settings load.</summary>
    private string SanitizedAiBaseUrl()
    {
        try
        {
            return new AiChatConfig(AiBaseUrl ?? string.Empty, "model").BaseUrl;
        }
        catch (ArgumentException)
        {
            return AiChatConfig.DefaultBaseUrl;
        }
    }
}

/// <summary>
/// DEV-7: shape rule for the Dev panel's user-chosen repo folder. Pure
/// string logic (no IO — existence checks stay in the shell): trim, strip
/// one pair of surrounding quotes, require rooted absolute form, reject
/// roots ("C:\" / UNC share root is never a repo), normalize via
/// Path.GetFullPath (UNC repo paths inside a share are accepted).
/// Anything unusable becomes "" = auto-discover, never an exception.
/// </summary>
public static class DevProjectPathRule
{
    public const int MaxLength = 260;

    public static string Sanitize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string trimmed = path.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1].Trim();
        }

        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return string.Empty;
            }

            // GetFullPath does NOT reject <>\"|?* on modern .NET — check
            // explicitly. Indexed loop: only the drive colon at position 1
            // is exempt (a later colon is an ADS-style segment — reject).
            // Length is enforced AFTER normalization below, so redundant
            // .\Sub\..\ segments that collapse under the cap still pass.
            char[] invalid = Path.GetInvalidFileNameChars();
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                bool isDriveColon = c == ':' && i == 1;
                if (c != Path.DirectorySeparatorChar
                    && c != Path.AltDirectorySeparatorChar
                    && !isDriveColon
                    && Array.IndexOf(invalid, c) >= 0)
                {
                    return string.Empty;
                }
            }

            string full = Path.GetFullPath(trimmed);
            string? root = Path.GetPathRoot(full);
            // Compare separator-trimmed: a UNC share root ("\\srv\share") and
            // its GetPathRoot ("\\srv\share\") differ by the trailing slash.
            if (root is not null
                && string.Equals(
                    full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty; // a root (drive or UNC share) is never a repository
            }

            // Normalize away a trailing separator ("E:\repo\" == "E:\repo").
            if (full.Length > (root?.Length ?? 0))
            {
                full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            return full.Length <= MaxLength ? full : string.Empty;
        }
        catch (Exception)
        {
            // Path.GetFullPath throws on some illegal shapes — untrusted
            // settings/import content must degrade to auto-discover.
            return string.Empty;
        }
    }
}
