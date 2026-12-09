using System.Text;
using System.Text.Json;
using Shiguang.App.Theming;
using Shiguang.App.Views;
using Shiguang.Core.About;
using Shiguang.Core.Ssh;
using Shiguang.Core.Vault;

namespace Shiguang.Tests;

/// <summary>
/// Trimming phase 2: the System.Text.Json source-generation
/// migration must be byte-for-byte invisible. The legacy literals
/// below were captured from the PRE-migration reflection code path
/// (default options for the payloads, Web defaults for the bridge)
/// — if a context ever drifts (naming policy, encoder, property
/// order), these tests go red before a stored vault blob or SSH
/// host becomes unreadable. Note the payload literals include the
/// get-only computed members (MaskedUsername / IsValid): the
/// reflection serializer wrote them into the blob, so the generated
/// serializer must write them too, and both readers must tolerate
/// them on the way back in.
/// </summary>
public sealed class StjSourceGenEquivalenceTests
{
    private const string LegacyPasswordJson = """{"SchemaVersion":1,"Title":"\u793A\u4F8B \u003CTitle\u003E \u0026 \u0022quoted\u0022","Username":"hao_123@qq.com","Password":"p@ss\nword","Url":"https://example.com/a?b=c","Notes":"\u5907\u6CE8 line1\nline2","IsFavorite":true,"Category":"\u90AE\u7BB1","Tags":["a","\u4E2D\u6587\u6807\u7B7E"],"LastUsedAt":"2026-12-01T08:30:00+08:00","MaskedUsername":"hao****@qq.com"}""";

    private const string LegacyPasswordDefaultsJson = """{"SchemaVersion":1,"Title":"plain","Username":"","Password":"","Url":"","Notes":"","IsFavorite":false,"Category":"","Tags":[],"LastUsedAt":null,"MaskedUsername":""}""";

    private const string LegacySshJson = """{"SchemaVersion":1,"Name":"Orange Pi \u5BB6\u91CC","Host":"10.0.0.29","Port":2222,"Username":"leon","AuthMethod":1,"Password":"unused","PrivateKey":"-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----","PrivateKeyPassphrase":"pp","Notes":"n","Tags":["home"],"IsValid":true}""";

    private const string LegacySshDefaultsJson = """{"SchemaVersion":1,"Name":"n","Host":"h","Port":22,"Username":"u","AuthMethod":0,"Password":"x","PrivateKey":"","PrivateKeyPassphrase":"","Notes":"","Tags":[],"IsValid":true}""";

    private static PasswordEntryPayload SamplePassword() => new()
    {
        SchemaVersion = 1,
        Title = "示例 <Title> & \"quoted\"",
        Username = "hao_123@qq.com",
        Password = "p@ss\nword",
        Url = "https://example.com/a?b=c",
        Notes = "备注 line1\nline2",
        IsFavorite = true,
        Category = "邮箱",
        Tags = ["a", "中文标签"],
        LastUsedAt = new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.FromHours(8)),
    };

    private static SshHostEntryPayload SampleSsh() => new()
    {
        SchemaVersion = 1,
        Name = "Orange Pi 家里",
        Host = "10.0.0.29",
        Port = 2222,
        Username = "leon",
        AuthMethod = SshAuthMethod.PrivateKey,
        Password = "unused",
        PrivateKey = "-----BEGIN OPENSSH PRIVATE KEY-----\nabc\n-----END OPENSSH PRIVATE KEY-----",
        PrivateKeyPassphrase = "pp",
        Notes = "n",
        Tags = ["home"],
    };

    [Fact]
    public void PasswordPayload_Serialize_MatchesLegacyBytes()
    {
        Assert.Equal(LegacyPasswordJson, Encoding.UTF8.GetString(SamplePassword().Serialize()));
        Assert.Equal(
            LegacyPasswordDefaultsJson,
            Encoding.UTF8.GetString(new PasswordEntryPayload { Title = "plain" }.Serialize()));
    }

    [Fact]
    public void PasswordPayload_Deserialize_LegacyBytes_RoundTrips()
    {
        var parsed = PasswordEntryPayload.Deserialize(Encoding.UTF8.GetBytes(LegacyPasswordJson));

        Assert.Equal("示例 <Title> & \"quoted\"", parsed.Title);
        Assert.Equal("hao_123@qq.com", parsed.Username);
        Assert.Equal("p@ss\nword", parsed.Password);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.FromHours(8)), parsed.LastUsedAt);
        Assert.Equal(["a", "中文标签"], parsed.Tags);
        Assert.Equal(LegacyPasswordJson, Encoding.UTF8.GetString(parsed.Serialize()));
    }

    [Fact]
    public void PasswordPayload_Deserialize_PreVersioningBytes_UsesSchemaDefault()
    {
        // Blobs written before payload versioning have no SchemaVersion
        // (and no computed members); the reader must still accept them.
        const string legacy = """{"Title":"old","Username":"u","Password":"p","Url":"","Notes":"","IsFavorite":false,"Category":"","Tags":[],"LastUsedAt":null}""";
        var parsed = PasswordEntryPayload.Deserialize(Encoding.UTF8.GetBytes(legacy));
        Assert.Equal(PasswordEntryPayload.CurrentSchemaVersion, parsed.SchemaVersion);
        Assert.Equal("old", parsed.Title);
    }

    [Fact]
    public void SshPayload_Serialize_MatchesLegacyBytes()
    {
        Assert.Equal(LegacySshJson, Encoding.UTF8.GetString(SampleSsh().Serialize()));
        Assert.Equal(
            LegacySshDefaultsJson,
            Encoding.UTF8.GetString(new SshHostEntryPayload
            {
                Name = "n",
                Host = "h",
                Username = "u",
                Password = "x",
            }.Serialize()));
    }

    [Fact]
    public void SshPayload_Deserialize_LegacyBytes_RoundTrips()
    {
        var parsed = SshHostEntryPayload.Deserialize(Encoding.UTF8.GetBytes(LegacySshJson));

        Assert.Equal("Orange Pi 家里", parsed.Name);
        Assert.Equal(SshAuthMethod.PrivateKey, parsed.AuthMethod);
        Assert.Equal(2222, parsed.Port);
        Assert.Equal(LegacySshJson, Encoding.UTF8.GetString(parsed.Serialize()));
    }

    [Fact]
    public void LicenseCatalog_Parse_KeepsCaseInsensitiveAndFullTextMapping()
    {
        const string json = """[{"NAME":"Comp A","version":"1.2.3","LICENSE":"MIT","note":"n1","fullText":"FULL TEXT"},{"name":"Comp B","Version":"4.5","license":"Apache-2.0","fullText":"TEXT B"}]""";

        var entries = LicenseCatalog.Parse(json);

        Assert.Equal(2, entries.Count);
        Assert.Equal("Comp A", entries[0].Name);
        Assert.Equal("1.2.3", entries[0].Version);
        Assert.Equal("MIT", entries[0].License);
        Assert.Equal("n1", entries[0].Note);
        Assert.Equal("FULL TEXT", entries[0].FullText);
        Assert.Equal("Comp B", entries[1].Name);
        Assert.Null(entries[1].Note);
        Assert.Equal("TEXT B", entries[1].FullText);
    }

    [Fact]
    public void LicenseCatalog_LoadEmbedded_StillParsesShippedCatalog()
    {
        var entries = LicenseCatalog.LoadEmbedded();
        Assert.NotEmpty(entries);
        Assert.All(entries, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Name)));
    }

    [Fact]
    public void EditorScript_SetTheme_MatchesLegacyWebJson()
    {
        const string paletteJson = """{"background":"#2F3335","foreground":"#E7EBEF","muted":"#D9DDE0","accent":"#F59E0B","codeBackground":"#202325","codeBorder":"#171A1C","divider":"#50565A"}""";
        Assert.Equal($"window.shiguang.setTheme({paletteJson});", EditorScript.SetTheme(EditorPalette.Dark));
        Assert.Equal($"window.shiguangVditor.setTheme({paletteJson});", VditorScript.SetTheme(EditorPalette.Dark));
    }

    [Fact]
    public void ScriptFactories_EncodeStrings_LikeWebOptionsOracle()
    {
        var webOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        const string tricky = "a\"b\\c\nd<e>&f 示例";

        Assert.Equal(
            $"window.shiguang.insertText({JsonSerializer.Serialize(tricky, webOptions)});",
            EditorScript.InsertText(tricky));
        Assert.Equal(
            $"window.shiguangVditor.insertValue({JsonSerializer.Serialize(tricky, webOptions)});",
            VditorScript.InsertValue(tricky));
    }

    [Fact]
    public void BridgeMessages_Deserialize_ViaContext_MatchesWebOracle()
    {
        var webOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        const string editorJson = """{"type":"selection-state","html":"<p>x</p>","dataUrl":null,"selectionState":{"heading":true,"bold":false,"italic":true,"strike":false,"bullet":true,"numbered":false,"quote":false,"code":true},"attachmentId":"att-1"}""";

        var viaContext = JsonSerializer.Deserialize(editorJson, EditorJsonContext.Default.EditorBridgeMessage);
        var viaOracle = JsonSerializer.Deserialize<EditorBridgeMessage>(editorJson, webOptions);

        Assert.NotNull(viaContext);
        Assert.Equal(viaOracle!.Type, viaContext!.Type);
        Assert.Equal(viaOracle.Html, viaContext.Html);
        Assert.Equal(viaOracle.AttachmentId, viaContext.AttachmentId);
        Assert.Equal(viaOracle.SelectionState!.Heading, viaContext.SelectionState!.Heading);
        Assert.Equal(viaOracle.SelectionState.Code, viaContext.SelectionState.Code);

        const string vditorJson = """{"type":"vditor-content-changed","source":"# hi"}""";
        var vditor = JsonSerializer.Deserialize(vditorJson, EditorJsonContext.Default.VditorBridgeMessage);
        Assert.Equal("vditor-content-changed", vditor!.Type);
        Assert.Equal("# hi", vditor.Source);
    }

    [Fact]
    public void BridgeMessages_Deserialize_IsCaseInsensitive_LikeWebDefaults()
    {
        var message = JsonSerializer.Deserialize(
            """{"TYPE":"ready","HTML":"<p>y</p>"}""",
            EditorJsonContext.Default.EditorBridgeMessage);
        Assert.Equal("ready", message!.Type);
        Assert.Equal("<p>y</p>", message.Html);
    }
}
