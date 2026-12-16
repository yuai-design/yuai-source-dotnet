using System.Text;
using System.Text.Json;

namespace Yuai.Source;

/// <summary>
/// Pure .NET source host driving the Yuai bytecode VM via P/Invoke with zero UI dependencies.
/// Drives WinUI 3 (`yuai-target-winui`), ASP.NET SSR, Avalonia, or headless tests.
/// </summary>
public sealed class YuaiHost : IDisposable
{
    private readonly byte[] _bundleBytes;
    private readonly IReadOnlyDictionary<string, SourceBinding> _sources;
    private IntPtr _handle;

    public TreeSnapshot CurrentSnapshot { get; private set; } = new();
    public event Action<TreeSnapshot>? SnapshotChanged;
    public event Action<string>? RouteRequested;

    public YuaiHost(
        byte[] bundleBytes,
        YuaiRoute? route = null,
        YuaiTarget? target = null,
        IReadOnlyDictionary<string, SourceBinding>? sources = null
    )
    {
        _bundleBytes = bundleBytes;
        _sources = sources ?? new Dictionary<string, SourceBinding>();
        _handle = NativeBridge.yuai_vm_init_with_target(
            bundleBytes,
            (nuint)bundleBytes.Length,
            (route ?? new YuaiRoute()).ToJson(),
            (target ?? YuaiTarget.DefaultWeb()).ToJson(),
            out var batchPtr
        );
        if (_handle == IntPtr.Zero)
        {
            throw new InvalidOperationException("Failed to initialize Yuai VM from .ybc bundle.");
        }
        var initBatch = NativeBridge.TakeString(batchPtr);
        if (initBatch is not null)
        {
            ResolveBatch(initBatch);
        }
        SyncTree();
    }

    public static byte[] CompileSource(string source)
    {
        var bytes = Encoding.UTF8.GetBytes(source);
        var ptr = NativeBridge.yuai_compile(bytes, (nuint)bytes.Length, out var len);
        if (ptr == IntPtr.Zero) throw new ArgumentException("Failed to compile Yuai source.");
        return NativeBridge.TakeBytes(ptr, len);
    }

    public static byte[] SignSnapshot(byte[] snapshot, byte[] secret)
    {
        var ptr = NativeBridge.yuai_snapshot_sign(snapshot, (nuint)snapshot.Length, secret, (nuint)secret.Length, out var len);
        if (ptr == IntPtr.Zero) throw new InvalidOperationException("Failed to sign snapshot.");
        return NativeBridge.TakeBytes(ptr, len);
    }

    public static byte[] VerifySnapshot(byte[] signed, byte[] secret)
    {
        var ptr = NativeBridge.yuai_snapshot_verify(signed, (nuint)signed.Length, secret, (nuint)secret.Length, out var len);
        if (ptr == IntPtr.Zero) throw new InvalidOperationException("Snapshot signature verification failed.");
        return NativeBridge.TakeBytes(ptr, len);
    }

    public void SendUserEvent(uint nodeId, string eventName, object? payload = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "user_event",
            node_id = nodeId,
            @event = eventName,
            payload
        });
        DispatchRaw(json);
    }

    public void SendHostEvent(string listenerId, object? payload = null)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "host_event",
            listener_id = listenerId,
            payload
        });
        DispatchRaw(json);
    }

    public bool TriggerShortcut(string spec)
    {
        var listener = CurrentSnapshot.ActiveListeners.FirstOrDefault(l => l.Kind == "shortcut" && l.Spec == spec);
        if (listener is null) return false;
        SendHostEvent(listener.ListenerId);
        return true;
    }

    public void SetTarget(YuaiTarget target)
    {
        EnsureOpen();
        var batch = NativeBridge.TakeString(NativeBridge.yuai_vm_set_target(_handle, target.ToJson()));
        if (batch is not null) ResolveBatch(batch);
        SyncTree();
    }

    public void Navigate(YuaiRoute route)
    {
        var json = JsonSerializer.Serialize(new
        {
            type = "route_changed",
            route = new { path = route.Path, @params = route.Params ?? new Dictionary<string, string>() }
        });
        DispatchRaw(json);
    }

    public byte[] SaveSnapshot()
    {
        EnsureOpen();
        var ptr = NativeBridge.yuai_vm_snapshot(_handle, out var len);
        return NativeBridge.TakeBytes(ptr, len);
    }

    public void RestoreSnapshot(byte[] snapshotBytes)
    {
        EnsureOpen();
        var restored = NativeBridge.yuai_vm_restore(
            _bundleBytes,
            (nuint)_bundleBytes.Length,
            snapshotBytes,
            (nuint)snapshotBytes.Length
        );
        if (restored == IntPtr.Zero) throw new InvalidOperationException("Failed to restore snapshot.");
        NativeBridge.yuai_vm_free(_handle);
        _handle = restored;
        SyncTree();
    }

    public string GetStatsJson()
    {
        EnsureOpen();
        return NativeBridge.TakeString(NativeBridge.yuai_vm_stats_json(_handle)) ?? "{}";
    }

    /// <summary>
    /// `yuai-wire/v1` Server -> Client VM handoff envelope.
    /// Snapshots the live VM, signs it with `SignSnapshot`, and returns a base64-encoded `HandoffEnvelope`.
    /// </summary>
    public HandoffEnvelope Handoff(
        byte[] secret,
        string bundleUrl,
        string bridgeUrl,
        string mode = "hydrate",
        string? bundleHash = null
    )
    {
        var raw = SaveSnapshot();
        var signed = SignSnapshot(raw, secret);
        var b64 = Convert.ToBase64String(signed);
        return new HandoffEnvelope(1, bundleUrl, b64, bridgeUrl, mode, bundleHash);
    }

    /// <summary>
    /// `yuai-wire/v1` Source Bridge batch handler (`POST <bridge_url>`).
    /// </summary>
    public BridgeBatchResponse HandleBridgeBatch(BridgeBatchRequest envelope) =>
        HandleBridgeBatch(envelope.Requests);

    /// <summary>
    /// `yuai-wire/v1` Source Bridge batch handler (`POST <bridge_url>`).
    /// </summary>
    public BridgeBatchResponse HandleBridgeBatch(IEnumerable<BridgeRequest> requests)
    {
        var responses = new List<BridgeResponse>();

        foreach (var req in requests)
        {
            if (req.Op is "subscribe" or "refresh")
            {
                var demandId = req.DemandId ?? "";
                var sourceName = req.Source ?? "";
                var queryName = req.Query ?? "";
                var args = ExtractArgs(req.Args);

                SourceBinding.SourceHandler? handler = null;
                if (_sources.TryGetValue(sourceName, out var binding))
                {
                    if (!binding.Queries.TryGetValue(queryName, out handler))
                        binding.Streams.TryGetValue(queryName, out handler);
                }

                if (handler is null)
                {
                    responses.Add(new BridgeResponse
                    {
                        Type = "data_result",
                        DemandId = demandId,
                        Ok = false,
                        Value = $"Unbound query {sourceName}.{queryName}",
                    });
                    continue;
                }

                try
                {
                    var val = handler(args);
                    responses.Add(new BridgeResponse
                    {
                        Type = "data_result",
                        DemandId = demandId,
                        Ok = true,
                        Value = val,
                    });
                }
                catch (Exception ex)
                {
                    responses.Add(new BridgeResponse
                    {
                        Type = "data_result",
                        DemandId = demandId,
                        Ok = false,
                        Value = ex.Message,
                    });
                }
            }
            else if (req.Op == "command")
            {
                var cmdId = req.CommandId ?? 0;
                var sourceName = req.Source ?? "";
                var cmdName = req.Command ?? "";
                var args = ExtractArgs(req.Args);

                if (!_sources.TryGetValue(sourceName, out var binding) ||
                    !binding.Commands.TryGetValue(cmdName, out var handler))
                {
                    responses.Add(new BridgeResponse
                    {
                        Type = "command_result",
                        CommandId = cmdId,
                        Ok = false,
                        Value = $"Unbound command {sourceName}.{cmdName}",
                    });
                    continue;
                }

                try
                {
                    var val = handler(args);
                    responses.Add(new BridgeResponse
                    {
                        Type = "command_result",
                        CommandId = cmdId,
                        Ok = true,
                        Value = val,
                    });
                }
                catch (Exception ex)
                {
                    responses.Add(new BridgeResponse
                    {
                        Type = "command_result",
                        CommandId = cmdId,
                        Ok = false,
                        Value = ex.Message,
                    });
                }
            }
            // `unsubscribe` produces no wire response.
        }

        return new BridgeBatchResponse { Responses = responses };
    }

    /// <summary>
    /// Parse a `yuai-wire/v1` JSON bridge batch (either `{ "requests": [...] }` or `[...]`)
    /// and return the serialized `{ "responses": [...] }` JSON string.
    /// </summary>
    public string HandleBridgeBatchJson(string requestJson)
    {
        using var doc = JsonDocument.Parse(requestJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            var list = JsonSerializer.Deserialize<List<BridgeRequest>>(requestJson) ?? new List<BridgeRequest>();
            return HandleBridgeBatch(list).ToJson();
        }
        var envelope = JsonSerializer.Deserialize<BridgeBatchRequest>(requestJson) ?? new BridgeBatchRequest();
        return HandleBridgeBatch(envelope).ToJson();
    }

    private static Dictionary<string, object?> ExtractArgs(Dictionary<string, JsonElement>? raw)
    {
        var map = new Dictionary<string, object?>();
        if (raw is null) return map;
        foreach (var kv in raw)
        {
            map[kv.Key] = kv.Value.ValueKind switch
            {
                JsonValueKind.String => kv.Value.GetString(),
                JsonValueKind.Number => kv.Value.TryGetInt64(out var l) ? l : kv.Value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => kv.Value.Clone(),
            };
        }
        return map;
    }

    private void DispatchRaw(string inputJson)
    {
        EnsureOpen();
        var batch = NativeBridge.TakeString(NativeBridge.yuai_vm_dispatch(_handle, inputJson));
        if (batch is not null) ResolveBatch(batch);
        SyncTree();
    }

    private void ResolveBatch(string initialJson)
    {
        var current = initialJson;
        for (var round = 0; round < 8; round++)
        {
            using var doc = JsonDocument.Parse(current);
            var root = doc.RootElement;

            if (root.TryGetProperty("routes", out var routesEl) && routesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in routesEl.EnumerateArray())
                {
                    if (r.TryGetProperty("path", out var p) && p.GetString() is string path)
                    {
                        RouteRequested?.Invoke(path);
                    }
                }
            }

            string? nextJson = null;

            if (root.TryGetProperty("commands", out var cmdsEl) && cmdsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var cmd in cmdsEl.EnumerateArray())
                {
                    var cmdId = cmd.GetProperty("command_id").GetUInt32();
                    var sourceName = cmd.GetProperty("source").GetString() ?? "";
                    var cmdName = cmd.GetProperty("command").GetString() ?? "";
                    var args = ExtractArgs(cmd.TryGetProperty("args", out var a) ? a : default);

                    bool ok;
                    object? val;
                    if (_sources.TryGetValue(sourceName, out var binding) &&
                        binding.Commands.TryGetValue(cmdName, out var handler))
                    {
                        try
                        {
                            val = handler(args);
                            ok = true;
                        }
                        catch (Exception ex)
                        {
                            val = ex.Message;
                            ok = false;
                        }
                    }
                    else
                    {
                        ok = false;
                        val = $"Unbound command {sourceName}.{cmdName}";
                    }

                    var reply = JsonSerializer.Serialize(new
                    {
                        type = "command_result",
                        command_id = cmdId,
                        ok,
                        value = val
                    });
                    nextJson = NativeBridge.TakeString(NativeBridge.yuai_vm_dispatch(_handle, reply));
                }
            }

            if (root.TryGetProperty("demands", out var demandsEl) && demandsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in demandsEl.EnumerateArray())
                {
                    var op = d.GetProperty("op").GetString();
                    if (op is not ("subscribe" or "refresh")) continue;

                    var demandId = d.GetProperty("demand_id").GetString() ?? "";
                    var kind = d.TryGetProperty("kind", out var kEl) ? kEl.GetString() : "query";
                    var sourceName = d.GetProperty("source").GetString() ?? "";
                    var queryName = d.GetProperty("query").GetString() ?? "";
                    var args = ExtractArgs(d.TryGetProperty("args", out var a) ? a : default);

                    if (!_sources.TryGetValue(sourceName, out var binding)) continue;
                    SourceBinding.SourceHandler? handler = null;
                    if (kind == "stream")
                    {
                        if (!binding.Streams.TryGetValue(queryName, out handler))
                            binding.Queries.TryGetValue(queryName, out handler);
                    }
                    else
                    {
                        binding.Queries.TryGetValue(queryName, out handler);
                    }
                    if (handler is null) continue;

                    bool ok;
                    object? val;
                    try
                    {
                        val = handler(args);
                        ok = true;
                    }
                    catch (Exception ex)
                    {
                        val = ex.Message;
                        ok = false;
                    }

                    var reply = JsonSerializer.Serialize(new
                    {
                        type = "data_result",
                        demand_id = demandId,
                        ok,
                        value = val
                    });
                    nextJson = NativeBridge.TakeString(NativeBridge.yuai_vm_dispatch(_handle, reply));
                }
            }

            if (nextJson is null) break;
            current = nextJson;
        }
    }

    private static Dictionary<string, object?> ExtractArgs(JsonElement el)
    {
        var map = new Dictionary<string, object?>();
        if (el.ValueKind != JsonValueKind.Object) return map;
        foreach (var prop in el.EnumerateObject())
        {
            map[prop.Name] = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Null => null,
                _ => prop.Value.Clone(),
            };
        }
        return map;
    }

    private void SyncTree()
    {
        var json = NativeBridge.TakeString(NativeBridge.yuai_vm_tree_json(_handle));
        if (json is null) return;
        CurrentSnapshot = TreeSnapshot.FromJson(json);
        SnapshotChanged?.Invoke(CurrentSnapshot);
    }

    private void EnsureOpen()
    {
        if (_handle == IntPtr.Zero) throw new ObjectDisposedException(nameof(YuaiHost));
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            NativeBridge.yuai_vm_free(_handle);
            _handle = IntPtr.Zero;
        }
    }
}
