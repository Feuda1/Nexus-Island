namespace Nexus.Core;

/// <summary>A named system-prompt preset for an AI conversation (AI-3).</summary>
public sealed record AiPreset(string Id, string Name, string SystemPrompt);

/// <summary>Built-in system-prompt presets shown in the island AI card.</summary>
public static class AiPresets
{
    public const string DefaultId = "assistant";

    private static readonly AiPreset[] Presets =
    {
        new("assistant", "Помощник", "Ты — помощник в острове Nexus Island. Отвечай кратко и по делу на русском языке."),
        new("brief", "Кратко", "Отвечай максимально кратко: только суть, без вступлений и заключений."),
        new("code", "Код", "Ты — сильный разработчик. Отвечай кодом с краткими пояснениями на русском языке."),
        new("translate", "Перевод", "Переводи текст пользователя на русский язык. Сохраняй формат и разметку оригинала. Если пользователь просит обратный перевод, переводи на английский."),
        new("explain", "Простыми словами", "Объясняй просто, человеческим языком, с примерами из повседневной жизни. Избегай жаргона."),
    };

    public static IReadOnlyList<AiPreset> All => Presets;

    /// <summary>Preset with the given id (case-insensitive), else the default preset.</summary>
    public static AiPreset ById(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (AiPreset preset in Presets)
            {
                if (string.Equals(preset.Id, id, StringComparison.OrdinalIgnoreCase))
                {
                    return preset;
                }
            }
        }

        return Presets.First(p => string.Equals(p.Id, DefaultId, StringComparison.Ordinal));
    }
}

/// <summary>
/// Conversation state for the island AI card (AI-3): a leading system message
/// from the active preset followed by user/assistant turns, capped at
/// <see cref="MaxMessages"/> with the oldest non-system turn dropped first.
/// </summary>
public sealed class AiConversation
{
    /// <summary>System message plus the last 40 turns.</summary>
    public const int MaxMessages = 41;

    private readonly List<AiMessage> _messages;

    public AiConversation(AiPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Preset = preset;
        _messages = new List<AiMessage> { AiMessage.System(preset.SystemPrompt) };
    }

    public AiPreset Preset { get; private set; }

    /// <summary>Snapshot copy; mutating the returned list cannot affect this conversation.</summary>
    public IReadOnlyList<AiMessage> Messages => new List<AiMessage>(_messages);

    public void AddUser(string content)
    {
        // AiMessage.User throws ArgumentNullException for null; blank text is
        // rejected here because a turn must carry something to send.
        AiMessage message = AiMessage.User(content);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new ArgumentException("User content must be non-blank.", nameof(content));
        }

        Append(message);
    }

    /// <summary>Appends an assistant turn; null/blank content is a no-op (e.g. empty stream).</summary>
    public void AddAssistant(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        Append(AiMessage.Assistant(content));
    }

    /// <summary>
    /// Appends a persisted row: only "user"/"assistant" roles with non-blank
    /// content survive; system rows are never restored (the preset owns it).
    /// </summary>
    public void AppendLoaded(string? role, string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        if (string.Equals(role, "user", StringComparison.OrdinalIgnoreCase))
        {
            Append(AiMessage.User(content));
        }
        else if (string.Equals(role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            Append(AiMessage.Assistant(content));
        }
    }

    /// <summary>Switches the preset: replaces the system message, keeps all turns.</summary>
    public void SetPreset(AiPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        Preset = preset;
        _messages[0] = AiMessage.System(preset.SystemPrompt);
    }

    /// <summary>
    /// Drops leading assistant turns so the first turn is a user message.
    /// Loaded histories can start mid-pair (odd newest-N cut); strict
    /// OpenAI-compatible endpoints may reject a leading assistant message.
    /// </summary>
    public void DropLeadingAssistantTurns()
    {
        while (_messages.Count > 1 && string.Equals(_messages[1].Role, "assistant", StringComparison.Ordinal))
        {
            _messages.RemoveAt(1);
        }
    }

    /// <summary>Drops all turns; the active preset and its system message stay.</summary>
    public void Clear()
    {
        AiMessage system = _messages[0];
        _messages.Clear();
        _messages.Add(system);
    }

    private void Append(AiMessage message)
    {
        _messages.Add(message);
        Trim();
    }

    private void Trim()
    {
        // Index 0 is the system message and is never removed.
        while (_messages.Count > MaxMessages)
        {
            _messages.RemoveAt(1);
        }
    }
}
