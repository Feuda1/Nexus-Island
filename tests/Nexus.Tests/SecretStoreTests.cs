using System.Text;
using Nexus.Core;
using NexusIsland.Platform;
using Xunit;

namespace Nexus.Tests;

public class SecretStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "nexus-secrets-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
            // Temp cleanup best-effort.
        }
    }

    [Fact]
    public void Roundtrip_PreservesValueAndHidesPlaintext()
    {
        var store = new SecretStore(_dir);
        const string secret = "sk-test-value-that-must-not-appear-in-file";

        store.Save("ai-api-key", secret);

        Assert.Equal(secret, store.TryLoad("ai-api-key"));

        // The blob on disk is DPAPI ciphertext: the plaintext must not appear verbatim.
        string file = Path.Combine(_dir, "ai-api-key.dpapi");
        Assert.True(File.Exists(file));
        string raw = Encoding.Latin1.GetString(File.ReadAllBytes(file));
        Assert.DoesNotContain(secret, raw);
    }

    [Fact]
    public void Save_OverwritesPreviousValue()
    {
        var store = new SecretStore(_dir);

        store.Save("k", "first");
        store.Save("k", "second");

        Assert.Equal("second", store.TryLoad("k"));
    }

    [Fact]
    public void TryLoad_MissingOrCorrupt_ReturnsNull()
    {
        var store = new SecretStore(_dir);
        Assert.Null(store.TryLoad("missing"));

        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Path.Combine(_dir, "broken.dpapi"), new byte[] { 1, 2, 3, 4 });
        Assert.Null(store.TryLoad("broken"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("key with space")]
    public void InvalidName_Throws(string name)
    {
        var store = new SecretStore(_dir);

        Assert.Throws<ArgumentException>(() => store.Save(name, "v"));
        Assert.Throws<ArgumentException>(() => store.TryLoad(name));
    }

    [Fact]
    public void Delete_RemovesValue()
    {
        var store = new SecretStore(_dir);
        store.Save("k", "v");
        Assert.True(store.Exists("k"));

        store.Delete("k");

        Assert.False(store.Exists("k"));
        Assert.Null(store.TryLoad("k"));
    }

    [Fact]
    public void CrossInstance_LoadsValueSavedByAnotherInstance()
    {
        new SecretStore(_dir).Save("shared", "value-from-other-instance");

        Assert.Equal("value-from-other-instance", new SecretStore(_dir).TryLoad("shared"));
    }

    [Fact]
    public void UnicodeAndEmptyValues_Roundtrip()
    {
        var store = new SecretStore(_dir);

        store.Save("unicode", "ключ-✓-祕密");
        store.Save("empty", string.Empty);

        Assert.Equal("ключ-✓-祕密", store.TryLoad("unicode"));
        Assert.Equal(string.Empty, store.TryLoad("empty"));
    }

    [Fact]
    public void Settings_AiDefaultsAndSanitize_FallbackOnInvalidBaseUrl()
    {
        var fresh = new IslandSettings().Sanitized();
        Assert.Equal(AiChatConfig.DefaultBaseUrl, fresh.AiBaseUrl);
        Assert.Equal(AiChatConfig.DefaultModel, fresh.AiModel);

        var broken = new IslandSettings { AiBaseUrl = "ftp://evil", AiModel = "  " }.Sanitized();
        Assert.Equal(AiChatConfig.DefaultBaseUrl, broken.AiBaseUrl);
        Assert.Equal(AiChatConfig.DefaultModel, broken.AiModel);

        var withSlash = new IslandSettings { AiBaseUrl = "https://api.example.com/v1/", AiModel = " m " }.Sanitized();
        Assert.Equal("https://api.example.com/v1", withSlash.AiBaseUrl);
        Assert.Equal("m", withSlash.AiModel);
    }
}
