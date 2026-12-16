using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yuai.Source;

public sealed record YuaiRoute(
    [property: JsonPropertyName("path")] string Path = "/",
    [property: JsonPropertyName("params")] Dictionary<string, string>? Params = null
)
{
    public string ToJson() => JsonSerializer.Serialize(new
    {
        path = Path,
        @params = Params ?? new Dictionary<string, string>()
    });
}

public sealed record YuaiTarget(
    [property: JsonPropertyName("port")] string Port,
    [property: JsonPropertyName("form")] string Form,
    [property: JsonPropertyName("scheme")] string Scheme,
    [property: JsonPropertyName("width")] uint Width,
    [property: JsonPropertyName("capabilities")] IReadOnlyList<string> Capabilities
)
{
    public static YuaiTarget DefaultWeb() => new(
        "web",
        "desktop",
        "light",
        1280,
        new[] { "hover", "pointer", "rich_layout" }
    );

    public string ToJson() => JsonSerializer.Serialize(this);
}

public sealed class SourceBinding
{
    public delegate object? SourceHandler(IReadOnlyDictionary<string, object?> args);

    private readonly Dictionary<string, SourceHandler> _queries = new();
    private readonly Dictionary<string, SourceHandler> _streams = new();
    private readonly Dictionary<string, SourceHandler> _commands = new();

    public IReadOnlyDictionary<string, SourceHandler> Queries => _queries;
    public IReadOnlyDictionary<string, SourceHandler> Streams => _streams;
    public IReadOnlyDictionary<string, SourceHandler> Commands => _commands;

    public SourceBinding Query(string name, SourceHandler handler)
    {
        _queries[name] = handler;
        return this;
    }

    public SourceBinding Stream(string name, SourceHandler handler)
    {
        _streams[name] = handler;
        return this;
    }

    public SourceBinding Command(string name, SourceHandler handler)
    {
        _commands[name] = handler;
        return this;
    }
}

public sealed class YuaiNode
{
    [JsonPropertyName("id")] public uint Id { get; set; }
    [JsonPropertyName("kind")] public string Kind { get; set; } = "element";
    [JsonPropertyName("tag")] public string? Tag { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
    [JsonPropertyName("style_id")] public string? StyleId { get; set; }
    [JsonPropertyName("extra_style_ids")] public List<string> ExtraStyleIds { get; set; } = new();
    [JsonPropertyName("style_props")] public Dictionary<string, string> StyleProps { get; set; } = new();
    [JsonPropertyName("attrs")] public Dictionary<string, string> Attrs { get; set; } = new();
    [JsonPropertyName("props")] public Dictionary<string, JsonElement> Props { get; set; } = new();
    [JsonPropertyName("events")] public List<string> Events { get; set; } = new();
    [JsonPropertyName("children")] public List<YuaiNode> Children { get; set; } = new();

    public bool IsText => Kind == "text";
    public bool HasEvent(string name) => Events.Contains(name);

    public string InlineText()
    {
        if (IsText) return Text ?? "";
        return string.Join(" ", Children.Select(c => c.InlineText()).Where(s => !string.IsNullOrEmpty(s)));
    }
}

public sealed class YuaiListener
{
    [JsonPropertyName("listener_id")] public string ListenerId { get; set; } = "";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("spec")] public string? Spec { get; set; }
}

public sealed class TreeSnapshot
{
    [JsonPropertyName("nodes")] public List<YuaiNode> Nodes { get; set; } = new();
    [JsonPropertyName("styles")] public Dictionary<string, Dictionary<string, string>> Styles { get; set; } = new();
    [JsonPropertyName("style_states")] public Dictionary<string, Dictionary<string, Dictionary<string, string>>> StyleStates { get; set; } = new();
    [JsonPropertyName("theme")] public Dictionary<string, string> Theme { get; set; } = new();
    [JsonPropertyName("active_listeners")] public List<YuaiListener> ActiveListeners { get; set; } = new();

    public Dictionary<string, string> ResolveStyles(YuaiNode node)
    {
        var merged = new Dictionary<string, string>();
        if (node.StyleId is not null && Styles.TryGetValue(node.StyleId, out var baseStyle))
        {
            foreach (var kv in baseStyle) merged[kv.Key] = kv.Value;
        }
        foreach (var extra in node.ExtraStyleIds)
        {
            if (Styles.TryGetValue(extra, out var extraStyle))
            {
                foreach (var kv in extraStyle) merged[kv.Key] = kv.Value;
            }
        }
        foreach (var kv in node.StyleProps)
        {
            var idx = kv.Key.LastIndexOf("--", StringComparison.Ordinal);
            var prop = idx >= 0 ? kv.Key[(idx + 2)..] : kv.Key;
            merged[prop] = kv.Value;
        }
        return merged;
    }

    public static TreeSnapshot FromJson(string json) =>
        JsonSerializer.Deserialize<TreeSnapshot>(json) ?? new TreeSnapshot();
}

/// <summary>
/// Server -> Client VM handoff envelope (`yuai-wire/v1`).
/// </summary>
public sealed record HandoffEnvelope(
    [property: JsonPropertyName("version")] int Version,
    [property: JsonPropertyName("bundle_url")] string BundleUrl,
    [property: JsonPropertyName("snapshot")] string Snapshot,
    [property: JsonPropertyName("bridge_url")] string BridgeUrl,
    [property: JsonPropertyName("mode")] string Mode = "hydrate",
    [property: JsonPropertyName("bundle_hash"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BundleHash = null
)
{
    public string ToJson() => JsonSerializer.Serialize(this);
}

/// <summary>
/// Incoming Client VM -> Server Sources request (`yuai-wire/v1`).
/// </summary>
public sealed class BridgeRequest
{
    [JsonPropertyName("op")] public string Op { get; set; } = "";
    [JsonPropertyName("demand_id")] public string? DemandId { get; set; }
    [JsonPropertyName("command_id")] public uint? CommandId { get; set; }
    [JsonPropertyName("source")] public string? Source { get; set; }
    [JsonPropertyName("query")] public string? Query { get; set; }
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("args")] public Dictionary<string, JsonElement>? Args { get; set; }
}

/// <summary>
/// Batched HTTP POST body for `POST <bridge_url>` (`yuai-wire/v1`).
/// </summary>
public sealed class BridgeBatchRequest
{
    [JsonPropertyName("requests")] public List<BridgeRequest> Requests { get; set; } = new();
}

/// <summary>
/// Outgoing Server Sources -> Client VM response (`yuai-wire/v1`).
/// </summary>
public sealed class BridgeResponse
{
    [JsonPropertyName("type")] public string Type { get; set; } = "";
    [JsonPropertyName("demand_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DemandId { get; set; }
    [JsonPropertyName("command_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? CommandId { get; set; }
    [JsonPropertyName("ok"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Ok { get; set; }
    [JsonPropertyName("value"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public object? Value { get; set; }
    [JsonPropertyName("op"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Op { get; set; }
    [JsonPropertyName("demands"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? Demands { get; set; }
}

/// <summary>
/// Batched HTTP POST response from `POST <bridge_url>` (`yuai-wire/v1`).
/// </summary>
public sealed class BridgeBatchResponse
{
    [JsonPropertyName("responses")] public List<BridgeResponse> Responses { get; set; } = new();

    public string ToJson() => JsonSerializer.Serialize(this);
}
