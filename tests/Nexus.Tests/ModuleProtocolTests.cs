using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class ModuleProtocolTests
{
    [Fact]
    public void Roundtrip_CommandAndEventMessages()
    {
        string line = ModuleMessageJson.Serialize(new ModuleMessage { Cmd = ModuleProtocol.CmdPing });
        var parsed = ModuleMessageJson.TryDeserialize(line);
        Assert.NotNull(parsed);
        Assert.Equal(ModuleProtocol.CmdPing, parsed!.Cmd);

        string evt = ModuleMessageJson.Serialize(new ModuleMessage
        {
            Event = ModuleProtocol.EventPong,
            Value = "23:59:01",
            Id = "sample-clock",
        });
        var parsedEvent = ModuleMessageJson.TryDeserialize(evt);
        Assert.Equal(ModuleProtocol.EventPong, parsedEvent!.Event);
        Assert.Equal("23:59:01", parsedEvent.Value);
        Assert.Equal("sample-clock", parsedEvent.Id);
    }

    [Fact]
    public void TryDeserialize_InvalidLinesReturnNull()
    {
        Assert.Null(ModuleMessageJson.TryDeserialize(null));
        Assert.Null(ModuleMessageJson.TryDeserialize(""));
        Assert.Null(ModuleMessageJson.TryDeserialize("   "));
        Assert.Null(ModuleMessageJson.TryDeserialize("{not json"));
        Assert.Null(ModuleMessageJson.TryDeserialize("42"));
    }

    [Fact]
    public void Manifest_ParsesValidAndRejectsIncomplete()
    {
        var ok = IsolatedModuleManifestJson.TryParse(
            """{"id":"x","name":"X","version":"1.0","description":"d","dll":"X.dll","entryType":"X.Mod"}""");
        Assert.NotNull(ok);
        Assert.Equal("x", ok!.Id);

        Assert.Null(IsolatedModuleManifestJson.TryParse("""{"name":"no-id"}"""));
        Assert.Null(IsolatedModuleManifestJson.TryParse("""{"id":"x"}""")); // no dll
        Assert.Null(IsolatedModuleManifestJson.TryParse("not json"));
    }
}
