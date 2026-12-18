using Yuai.Source;

var src = """
use generic.*
source Notes {
  query summary(tag: String) : String
  command clear(tag: String) : Result(String, String) invalidates [summary]
}

component Main {
  fun render {
    <Column>
      {when Notes.summary(tag: "win") {
        Ready(msg) => <Text>{msg}</Text>
      }}
      <Button onClick={Notes.clear(tag: "win")}>"Clear"</Button>
    </Column>
  }
}
""";

var bundle = YuaiHost.CompileSource(src);
var count = 7;
var sources = new Dictionary<string, SourceBinding>
{
    ["Notes"] = new SourceBinding()
        .Query("summary", args => $"{args["tag"]}:{count}")
        .Command("clear", args => { count = 0; return $"cleared:{args["tag"]}"; })
};

using var host = new YuaiHost(bundle, new YuaiRoute("/"), YuaiTarget.DefaultWeb(), sources);
var initial = host.CurrentSnapshot.Nodes[0].InlineText();
if (!initial.Contains("win:7")) throw new Exception($"Expected win:7, got {initial}");

static uint? FindTag(IEnumerable<YuaiNode> nodes, string tag)
{
    foreach (var n in nodes)
    {
        if (n.Tag == tag) return n.Id;
        var child = FindTag(n.Children, tag);
        if (child is not null) return child;
    }
    return null;
}

var btnId = FindTag(host.CurrentSnapshot.Nodes, "Button") ?? throw new Exception("Button not found");
host.SendUserEvent(btnId, "click");
var after = host.CurrentSnapshot.Nodes[0].InlineText();
if (!after.Contains("win:0")) throw new Exception($"Expected win:0 after invalidation, got {after}");

var snap = host.SaveSnapshot();
var secret = System.Text.Encoding.UTF8.GetBytes("dotnet-secret");
var signed = YuaiHost.SignSnapshot(snap, secret);
var verified = YuaiHost.VerifySnapshot(signed, secret);
if (!verified.SequenceEqual(snap)) throw new Exception("Snapshot sign/verify roundtrip mismatch");

// yuai-wire/v1 handoff + Source Bridge batch
var envelope = host.Handoff(secret, "/assets/app.ybc", "/_yuai/bridge", "hydrate");
if (envelope.Version != 1 || envelope.BundleUrl != "/assets/app.ybc" || envelope.BridgeUrl != "/_yuai/bridge" || envelope.Mode != "hydrate")
    throw new Exception("Invalid HandoffEnvelope fields");
var decodedSigned = Convert.FromBase64String(envelope.Snapshot);
if (!YuaiHost.VerifySnapshot(decodedSigned, secret).SequenceEqual(snap))
    throw new Exception("Handoff envelope snapshot verification failed");

count = 42;
var bridgeJson = host.HandleBridgeBatchJson("""
{
  "requests": [
    { "op": "subscribe", "demand_id": "d1", "source": "Notes", "query": "summary", "args": { "tag": "win" } },
    { "op": "command", "command_id": 7, "source": "Notes", "command": "clear", "args": { "tag": "win" } },
    { "op": "refresh", "demand_id": "d1", "source": "Notes", "query": "summary", "args": { "tag": "win" } },
    { "op": "unsubscribe", "demand_id": "d1" }
  ]
}
""");
if (!bridgeJson.Contains("win:42") || !bridgeJson.Contains("cleared:win") || !bridgeJson.Contains("win:0"))
    throw new Exception($"Unexpected bridge response: {bridgeJson}");

Console.WriteLine("Yuai.Source (.NET P/Invoke -> libyuai) end-to-end test PASSED!");
