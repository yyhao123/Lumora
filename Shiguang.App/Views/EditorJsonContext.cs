using System.Text.Json;
using System.Text.Json.Serialization;
using Shiguang.App.Theming;

namespace Shiguang.App.Views;

/// <summary>
/// Source-generated JSON metadata for the editor bridge domain —
/// both WebView channels (trimming phase 2). Every entry point here
/// previously used reflection with
/// <see cref="System.Text.Json.JsonSerializerDefaults.Web"/> options;
/// the generated context carries exactly those defaults, so the wire
/// format is unchanged: palette objects serialize with camelCase
/// keys for the pages' setTheme, bridge messages deserialize
/// case-insensitively, and plain strings encode as JSON string
/// literals for the script factories. Pinned by
/// StjSourceGenEquivalenceTests.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(EditorPalette))]
[JsonSerializable(typeof(EditorBridgeMessage))]
[JsonSerializable(typeof(VditorBridgeMessage))]
public sealed partial class EditorJsonContext : JsonSerializerContext;
