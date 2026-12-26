namespace Shiguang.Core.Ai;

/// <summary>How sensitive one local AI tool is (dsh-go seat-permission shape, tightened for Shiguang).</summary>
public enum AiToolSensitivity
{
    /// <summary>Aggregates only (L0).</summary>
    Aggregate,

    /// <summary>Titles / dates / metadata (L1).</summary>
    Metadata,

    /// <summary>Body snippets (L2, preview-confirmed).</summary>
    Snippet,

    /// <summary>Whole entry inside a user-granted directory (directory authorization).</summary>
    FullEntry,

    /// <summary>Writes local data; only ever runs from a user-approved card, never from the model.</summary>
    Write,
}

/// <summary>
/// One local tool the AI feature may use. Tools run on-device, before
/// anything is sent: the model never calls back into the app and
/// never decides how much data it gets (local routing decides).
/// </summary>
public sealed record AiToolDescriptor(
    string Name,
    AiToolSensitivity Sensitivity,
    bool IsWrite);

/// <summary>
/// The local tool registry. Hard rule, enforced here rather than by
/// convention: the password vault is never registered as a tool, at
/// any tier, in any feature. Registering a vault-named tool throws,
/// so a future feature cannot quietly widen the surface.
/// </summary>
public sealed class AiToolRegistry
{
    private readonly Dictionary<string, AiToolDescriptor> _tools =
        new(StringComparer.Ordinal);

    public IReadOnlyCollection<AiToolDescriptor> Tools => _tools.Values;

    public void Register(AiToolDescriptor tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        if (tool.Name.Contains("vault", StringComparison.OrdinalIgnoreCase)
            || tool.Name.Contains("password", StringComparison.OrdinalIgnoreCase)
            || tool.Name.Contains("保险库", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The password vault is never an AI tool.");
        }

        _tools[tool.Name] = tool;
    }

    public bool Contains(string name) => _tools.ContainsKey(name);

    /// <summary>The built-in read-only tool set for chat + organize. Writes are approval-card actions, not model tools.</summary>
    public static AiToolRegistry CreateDefault()
    {
        var registry = new AiToolRegistry();
        registry.Register(new AiToolDescriptor(
            "accounting_stats", AiToolSensitivity.Aggregate, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            "diary_stats", AiToolSensitivity.Aggregate, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            "diary_titles", AiToolSensitivity.Metadata, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            "search_diary", AiToolSensitivity.Snippet, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            "organize_candidates", AiToolSensitivity.Snippet, IsWrite: false));
        // Directory tools exist only when the user granted 时光AI a
        // top-level directory; AiActionService gates every call and
        // writes additionally pass a user preview-confirm card.
        registry.Register(new AiToolDescriptor(
            AiTools.ListDirectories, AiToolSensitivity.Metadata, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            AiTools.SearchEntries, AiToolSensitivity.Snippet, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            AiTools.ReadEntry, AiToolSensitivity.FullEntry, IsWrite: false));
        registry.Register(new AiToolDescriptor(
            AiTools.CreateEntry, AiToolSensitivity.Write, IsWrite: true));
        registry.Register(new AiToolDescriptor(
            AiTools.AppendEntry, AiToolSensitivity.Write, IsWrite: true));
        registry.Register(new AiToolDescriptor(
            AiTools.UpdateEntry, AiToolSensitivity.Write, IsWrite: true));
        registry.Register(new AiToolDescriptor(
            AiTools.DeleteEntry, AiToolSensitivity.Write, IsWrite: true));
        // 记账直入：no confirm card (user ruling); receipt in chat.
        registry.Register(new AiToolDescriptor(
            AiTools.AccountingAdd, AiToolSensitivity.Write, IsWrite: true));
        return registry;
    }
}
