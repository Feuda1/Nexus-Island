using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class AiConversationTests
{
    private static AiPreset Assistant => AiPresets.ById(AiPresets.DefaultId);

    // --- Presets ---

    [Fact]
    public void Presets_All_HasFiveWithUniqueIdsAndNonBlankText()
    {
        Assert.Equal(5, AiPresets.All.Count);
        Assert.Equal(5, AiPresets.All.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(AiPresets.All, preset =>
        {
            Assert.False(string.IsNullOrWhiteSpace(preset.Name));
            Assert.False(string.IsNullOrWhiteSpace(preset.SystemPrompt));
        });
    }

    [Fact]
    public void Presets_ById_ExactMatch()
    {
        Assert.Equal("brief", AiPresets.ById("brief").Id);
        Assert.Equal("Кратко", AiPresets.ById("brief").Name);
        Assert.Equal("explain", AiPresets.ById("explain").Id);
    }

    [Fact]
    public void Presets_ById_CaseInsensitive()
    {
        Assert.Equal("code", AiPresets.ById("CODE").Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("no-such-preset")]
    public void Presets_ById_NullBlankUnknown_FallsBackToDefault(string? id)
    {
        Assert.Equal(AiPresets.DefaultId, AiPresets.ById(id).Id);
    }

    [Fact]
    public void Presets_Default_IsAssistantMentioningNexusIsland()
    {
        AiPreset preset = AiPresets.ById(AiPresets.DefaultId);
        Assert.Equal("assistant", preset.Id);
        Assert.Contains("Nexus Island", preset.SystemPrompt);
    }

    // --- Conversation basics ---

    [Fact]
    public void Conversation_InitialMessages_IsOnlySystem()
    {
        var conversation = new AiConversation(Assistant);

        AiMessage message = Assert.Single(conversation.Messages);
        Assert.Equal("system", message.Role);
        Assert.Equal(Assistant.SystemPrompt, message.Content);
        Assert.Equal(Assistant, conversation.Preset);
    }

    [Fact]
    public void Conversation_NullPreset_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new AiConversation(null!));
    }

    [Fact]
    public void Conversation_AddUserAndAssistant_KeepsOrderRolesAndContentAsIs()
    {
        var conversation = new AiConversation(Assistant);

        conversation.AddUser("  привет  ");
        conversation.AddAssistant("ответ");

        Assert.Equal(3, conversation.Messages.Count);
        Assert.Equal(("user", "  привет  "), (conversation.Messages[1].Role, conversation.Messages[1].Content));
        Assert.Equal(("assistant", "ответ"), (conversation.Messages[2].Role, conversation.Messages[2].Content));
    }

    [Fact]
    public void Conversation_AddUserNull_ThrowsArgumentNull()
    {
        var conversation = new AiConversation(Assistant);

        Assert.Throws<ArgumentNullException>(() => conversation.AddUser(null!));
        Assert.Single(conversation.Messages);
    }

    [Fact]
    public void Conversation_AddUserBlank_ThrowsArgument()
    {
        var conversation = new AiConversation(Assistant);

        Assert.Throws<ArgumentException>(() => conversation.AddUser("  "));
        Assert.Single(conversation.Messages);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Conversation_AddAssistantBlank_IsNoOp(string? content)
    {
        var conversation = new AiConversation(Assistant);

        conversation.AddAssistant(content);

        Assert.Single(conversation.Messages);
    }

    [Fact]
    public void Conversation_AppendLoaded_UserAndAssistant_AreAppended()
    {
        var conversation = new AiConversation(Assistant);

        conversation.AppendLoaded("user", "вопрос");
        conversation.AppendLoaded("ASSISTANT", "ответ");

        Assert.Equal(3, conversation.Messages.Count);
        Assert.Equal("user", conversation.Messages[1].Role);
        Assert.Equal("assistant", conversation.Messages[2].Role);
    }

    [Theory]
    // role, content: system/unknown roles and blank/null content are all ignored.
    [InlineData("system", "чужой system")]
    [InlineData("tool", "тул")]
    [InlineData(null, "без роли")]
    [InlineData("user", null)]
    [InlineData("user", "")]
    [InlineData("user", "  ")]
    [InlineData("assistant", null)]
    public void Conversation_AppendLoaded_IgnoredRows_AreSkipped(string? role, string? content)
    {
        var conversation = new AiConversation(Assistant);

        conversation.AppendLoaded(role, content);

        Assert.Single(conversation.Messages);
    }

    [Fact]
    public void Conversation_SetPreset_ReplacesSystemKeepsTurnsAndUpdatesPreset()
    {
        var conversation = new AiConversation(Assistant);
        conversation.AddUser("привет");
        conversation.AddAssistant("здравствуй");

        AiPreset code = AiPresets.ById("code");
        conversation.SetPreset(code);

        Assert.Equal(code, conversation.Preset);
        Assert.Equal(3, conversation.Messages.Count);
        Assert.Equal("system", conversation.Messages[0].Role);
        Assert.Equal(code.SystemPrompt, conversation.Messages[0].Content);
        Assert.Equal("привет", conversation.Messages[1].Content);
        Assert.Equal("здравствуй", conversation.Messages[2].Content);
    }

    [Fact]
    public void Conversation_Clear_KeepsOnlySystemAndPreset()
    {
        AiPreset brief = AiPresets.ById("brief");
        var conversation = new AiConversation(brief);
        conversation.AddUser("привет");
        conversation.AddAssistant("здравствуй");

        conversation.Clear();

        Assert.Equal(brief, conversation.Preset);
        AiMessage message = Assert.Single(conversation.Messages);
        Assert.Equal("system", message.Role);
        Assert.Equal(brief.SystemPrompt, message.Content);
    }

    // --- Trimming ---

    [Fact]
    public void Conversation_Trimming_KeepsSystemAndLastFortyTurns()
    {
        var conversation = new AiConversation(Assistant);
        for (int i = 1; i <= 50; i++)
        {
            conversation.AddUser($"u{i}");
            conversation.AddAssistant($"a{i}");
        }

        // 100 turns added, only the last 40 survive: turns 61..100.
        // Turn 61 is u31 (turn 2i-1 is user i), turn 100 is a50.
        Assert.Equal(AiConversation.MaxMessages, conversation.Messages.Count);
        Assert.Equal("system", conversation.Messages[0].Role);
        Assert.Equal(Assistant.SystemPrompt, conversation.Messages[0].Content);
        Assert.Equal(("user", "u31"), (conversation.Messages[1].Role, conversation.Messages[1].Content));
        AiMessage last = conversation.Messages[^1];
        Assert.Equal(("assistant", "a50"), (last.Role, last.Content));
    }

    [Fact]
    public void Conversation_DropLeadingAssistantTurns_FixesMisalignedLoad()
    {
        var conversation = new AiConversation(Assistant);
        // Legacy/misaligned newest-N cut: history starts mid-pair.
        conversation.AppendLoaded("assistant", "orphan answer");
        conversation.AppendLoaded("assistant", "another orphan");
        conversation.AppendLoaded("user", "real question");
        conversation.AppendLoaded("assistant", "real answer");

        conversation.DropLeadingAssistantTurns();

        Assert.Equal(3, conversation.Messages.Count);
        Assert.Equal("system", conversation.Messages[0].Role);
        Assert.Equal("user", conversation.Messages[1].Role);
        Assert.Equal("real question", conversation.Messages[1].Content);
    }

    [Fact]
    public void Settings_Sanitize_NormalizesAiPresetAndPreservesHistoryFlag()
    {
        var settings = new IslandSettings { AiPresetId = "no-such-preset", AiHistoryEnabled = false };
        var sanitized = settings.Sanitized();
        Assert.Equal(AiPresets.DefaultId, sanitized.AiPresetId);
        Assert.False(sanitized.AiHistoryEnabled);

        var known = new IslandSettings { AiPresetId = "CODE", AiHistoryEnabled = true }.Sanitized();
        Assert.Equal("code", known.AiPresetId);
        Assert.True(known.AiHistoryEnabled);
    }

    // --- Snapshot isolation ---

    [Fact]
    public void Conversation_Messages_SnapshotMutationDoesNotAffectInternalState()
    {
        var conversation = new AiConversation(Assistant);
        conversation.AddUser("привет");

        IReadOnlyList<AiMessage> snapshot = conversation.Messages;
        if (snapshot is List<AiMessage> list)
        {
            list.Clear();
        }

        Assert.Equal(2, conversation.Messages.Count);
        Assert.Equal("user", conversation.Messages[1].Role);
    }
}
