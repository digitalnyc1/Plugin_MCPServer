using GeniePlugin.Interfaces;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Plugin_MCPServer;

/// <summary>
/// Genie4 plugin hosting a minimal MCP server (JSON-RPC over HTTP POST) that exposes game text and command sending.
/// Endpoint: http://{MCPServer.Host}:{port}/{MCPServer.Endpoint} (defaults: 127.0.0.1, mcp). The port is
/// MCPServer.Port (default 8765), or the next free one if that's in use.
/// Type /mcpserver to show the endpoint, or /mcpserver restart to rebind after changing those variables.
/// </summary>
public class McpServerPlugin : IPlugin
{
    private const int MaxBufferLines = 2000;
    private const string ProtocolVersion = "2025-03-26";
    private const int DefaultTimeoutMs = 5000;
    private const int MaxTimeoutMs = 60000;
    private const string RoundtimeVariable = "MCPServer.roundtime";
    private const string SlashCommand = "/mcpserver";
    private const int ReplySettleMs = 300;
    private const int MaxPortAttempts = 10;

    // Nested containers add a suffix after the container id, e.g. "get #1 in #2 in a watery portal".
    private static readonly Regex ItemRegex = new(@"<d cmd=['""]get #(\d+) in #(\d+)[^'""]*['""]>([^<]*)</d>", RegexOptions.Compiled);
    private static readonly Regex TextPromptRegex = new(@"^R?>$", RegexOptions.Compiled);

    private IHost? _host;
    private bool _enabled = true;

    private readonly object _serverLock = new();
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;

    private readonly object _lock = new();
    private readonly List<GameLine> _buffer = new();
    private long _nextId = 1;
    private long _lastPromptId;
    private long _roundtimeEndTicks;    // Environment.TickCount64 when roundtime ends
    private readonly SemaphoreSlim _commandGate = new(1, 1); // one command in flight at a time

    public string Name => "MCP Server";
    public string Version => "1.1.0";
    public string Author => "Plugin_MCPServer";
    public string Description => "Runs an MCP server so AI clients can read DragonRealms game text and send commands.";

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void Initialize(IHost host)
    {
        _host = host;
        if (string.IsNullOrEmpty(_host.get_Variable("MCPServer.Port")))
            _host.SendText("#var MCPServer.Port 8765");
        if (string.IsNullOrEmpty(_host.get_Variable("MCPServer.Host")))
            _host.SendText("#var MCPServer.Host 127.0.0.1");
        if (string.IsNullOrEmpty(_host.get_Variable("MCPServer.Endpoint")))
            _host.SendText("#var MCPServer.Endpoint mcp");
        StartServer();
    }

    public void Show()
    {
        // Report the bound prefix; the MCPServer variables may have changed since startup.
        lock (_serverLock)
            _host?.EchoText(_listener is { IsListening: true }
                ? $"MCP Server listening at {_listener.Prefixes.First()}"
                : "MCP Server is not running. Type /mcpserver restart to start it.");
    }

    public void VariableChanged(string Variable)
    {
        if (!_enabled || Variable != "roundtime") return;
        // Genie sets $roundtime on every prompt, already corrected for server clock skew.
        var value = _host?.get_Variable("roundtime");
        lock (_lock)
        {
            _roundtimeEndTicks = int.TryParse(value, out var rt) && rt > 0
                ? Environment.TickCount64 + rt * 1000L
                : 0;
        }
    }

    public string ParseInput(string Text)
    {
        var trimmed = Text.Trim();
        if (!trimmed.StartsWith(SlashCommand, StringComparison.OrdinalIgnoreCase)) return Text;
        if (trimmed.Length > SlashCommand.Length && !char.IsWhiteSpace(trimmed[SlashCommand.Length])) return Text;
        var arg = trimmed[SlashCommand.Length..].Trim();

        if (arg.Equals("restart", StringComparison.OrdinalIgnoreCase))
        {
            StopServer();
            StartServer();
        }
        else
        {
            Show();
        }
        return ""; // Genie sends nothing to the game for empty input.
    }

    public string ParseText(string Text, string Window)
    {
        if (_enabled && !string.IsNullOrWhiteSpace(Text))
            AddLine("text", Window, Text.TrimEnd('\r', '\n'), TextPromptRegex.IsMatch(Text.Trim()));
        return Text;
    }

    public void ParseXML(string XML)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(XML)) return;
        var xml = XML.TrimEnd('\r', '\n');
        lock (_lock)
        {
            AddLineLocked("xml", null, xml, xml.Contains("<prompt", StringComparison.Ordinal));
        }
    }

    public void ParentClosing() => StopServer();

    private void AddLine(string source, string? window, string text, bool isPrompt)
    {
        lock (_lock) AddLineLocked(source, window, text, isPrompt);
    }

    // Caller must hold _lock.
    private void AddLineLocked(string source, string? window, string text, bool isPrompt)
    {
        var id = _nextId++;
        _buffer.Add(new GameLine(id, DateTime.UtcNow, source, window, text));
        if (isPrompt) _lastPromptId = id;
        if (_buffer.Count > MaxBufferLines)
            _buffer.RemoveRange(0, _buffer.Count - MaxBufferLines);
        Monitor.PulseAll(_lock);
    }

    // Caller must hold _lock.
    private long RoundtimeRemaining()
    {
        var remainingMs = _roundtimeEndTicks - Environment.TickCount64;
        return remainingMs <= 0 ? 0 : (remainingMs + 999) / 1000;
    }

    // Caller must hold _lock. Returns matching lines after sinceId (the newest maxLines if set),
    // whether earlier lines were dropped, and the id of the first line returned.
    private (List<GameLine> Lines, bool Truncated, long FirstId) Query(long sinceId, int? maxLines, string source, string? window)
    {
        var firstAvailable = _buffer.Count > 0 ? _buffer[0].Id : _nextId;
        var truncated = sinceId + 1 < firstAvailable;
        var lines = _buffer.Where(l => l.Id > sinceId && Matches(l, source, window)).ToList();
        if (maxLines is int max && lines.Count > max)
        {
            lines = lines.GetRange(lines.Count - max, max);
            truncated = true;
        }
        return (lines, truncated, lines.Count > 0 ? lines[0].Id : firstAvailable);
    }

    // Window filters apply to text lines only; unnamed text is the main window.
    private static bool Matches(GameLine line, string source, string? window) =>
        (source == "all" || line.Source == source) &&
        (window is null || line.Source != "text" || string.Equals(line.Window ?? "main", window, StringComparison.OrdinalIgnoreCase));

    private static string FormatLines(IEnumerable<GameLine> lines, string source)
    {
        var sb = new StringBuilder();
        foreach (var l in lines)
        {
            sb.Append('[').Append(l.Id).Append("] ");
            if (source == "all")
                sb.Append('(').Append(l.Source).Append(l.Window is null ? "" : ":" + l.Window).Append(") ");
            sb.AppendLine(l.Text);
        }
        return sb.ToString();
    }

    // Sends a command and waits for the prompt that ends its reply, or until timeoutMs passes.
    // Returns the buffer id from before the send; lines with a larger id belong to the reply.
    private (long BaselineId, bool PromptReceived) SendAndWaitForPrompt(IHost host, string command, int timeoutMs, bool waitForRoundtime)
    {
        long baseline;
        lock (_lock)
        {
            while (waitForRoundtime && RoundtimeRemaining() > 0)
                Monitor.Wait(_lock, 250);
            baseline = _nextId - 1;
        }

        host.SendText(command);

        lock (_lock) return (baseline, WaitForPromptLocked(baseline, timeoutMs));
    }

    // Caller must hold _lock. Returns true once a prompt after baselineId is the newest line and has
    // stayed the newest for ReplySettleMs. A prompt followed by more output keeps the wait going.
    private bool WaitForPromptLocked(long baselineId, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var seenId = _nextId;
        var quietSince = Environment.TickCount64;
        while (true)
        {
            var now = Environment.TickCount64;
            if (_nextId != seenId)
            {
                seenId = _nextId;
                quietSince = now;
            }
            if (_lastPromptId > baselineId && _lastPromptId == _nextId - 1 && now - quietSince >= ReplySettleMs)
                return true;
            var remaining = deadline - now;
            if (remaining <= 0) return false;
            Monitor.Wait(_lock, (int)Math.Min(remaining, ReplySettleMs));
        }
    }

    // Caller must hold _lock. Waits until a line matching the filters arrives after baselineId, or timeoutMs passes.
    private void WaitForLinesLocked(long baselineId, int timeoutMs, string source, string? window)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Query(baselineId, null, source, window).Lines.Count == 0)
        {
            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) return;
            Monitor.Wait(_lock, (int)remaining);
        }
    }

    // Runs one command at a time, so each reply is read from its own baseline.
    private JsonObject Serialized(Func<JsonObject> action)
    {
        _commandGate.Wait();
        try { return action(); }
        finally { _commandGate.Release(); }
    }

    // Text defaults to the main window. An explicit window or includeAllWindows changes that.
    private static string? WindowFilter(JsonObject? args)
    {
        var window = ArgString(args, "window");
        if (!string.IsNullOrWhiteSpace(window)) return window;
        return ArgBool(args, "includeAllWindows") == true ? null : "main";
    }

    private int Port()
    {
        return int.TryParse(_host?.get_Variable("MCPServer.Port"), out var p) && p > 0 ? p : 8765;
    }

    private string EndpointPath()
    {
        var path = (_host?.get_Variable("MCPServer.Endpoint") ?? "").Trim('/', ' ');
        return path.Length == 0 ? "mcp" : path;
    }

    private string HostName()
    {
        var h = (_host?.get_Variable("MCPServer.Host") ?? "").Trim();
        if (h.Length == 0) return "127.0.0.1";
        return h is "0.0.0.0" or "*" or "+" ? "+" : h;
    }

    private string Endpoint(int port) => $"http://{HostName()}:{port}/{EndpointPath()}/";

    // 183 = another HTTP listener has the URL, 32 = another program has the port. 5 (access denied) means
    // another process has the port under a different host name (127.0.0.1 vs localhost), but only if the
    // port is taken; otherwise it's a real permissions error.
    private static bool IsPortInUse(Exception ex, int port) =>
        ex is HttpListenerException { ErrorCode: var code } &&
        (code is 32 or 183 || (code == 5 && IsListening(port)));

    private static bool IsListening(int port) =>
        IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port);

    private void StartServer()
    {
        lock (_serverLock)
        {
            if (_listener != null) return;
            var basePort = Port();
            for (var port = basePort; ; port++)
            {
                var endpoint = Endpoint(port);
                var listener = new HttpListener();
                try
                {
                    listener.Prefixes.Add(endpoint);
                    listener.Start();
                }
                catch (Exception ex)
                {
                    listener.Close();
                    if (IsPortInUse(ex, port) && port - basePort < MaxPortAttempts - 1 && port < IPEndPoint.MaxPort) continue;
                    _host?.EchoText($"MCP Server failed to start (last tried {endpoint}): {ex.Message}");
                    return;
                }
                _listener = listener;
                _cts = new CancellationTokenSource();
                var token = _cts.Token;
                _ = Task.Run(() => AcceptLoop(listener, token));
                _host?.EchoText($"MCP Server started at {endpoint}");
                return;
            }
        }
    }

    private void StopServer()
    {
        lock (_serverLock)
        {
            try
            {
                _cts?.Cancel();
                _listener?.Close();
            }
            catch { }
            _cts?.Dispose();
            _cts = null;
            _listener = null;
        }
    }

    private async Task AcceptLoop(HttpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleRequest(ctx));
        }
    }

    private async Task HandleRequest(HttpListenerContext ctx)
    {
        try
        {
            if (ctx.Request.HttpMethod != "POST")
            {
                ctx.Response.StatusCode = 405;
                ctx.Response.Close();
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8))
                body = await reader.ReadToEndAsync();

            JsonNode? root = JsonNode.Parse(body);
            JsonNode? result;
            if (root is JsonArray batch)
            {
                var arr = new JsonArray();
                foreach (var item in batch)
                {
                    var r = Process(item);
                    if (r != null) arr.Add(r);
                }
                result = arr.Count > 0 ? arr : null;
            }
            else
            {
                result = Process(root);
            }

            if (result == null)
            {
                ctx.Response.StatusCode = 202;
                ctx.Response.Close();
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(result.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.StatusCode = 400; ctx.Response.Close(); } catch { }
        }
    }

    private JsonNode? Process(JsonNode? req)
    {
        if (req is not JsonObject obj) return Error(null, -32600, "Invalid request");
        var id = obj["id"]?.DeepClone();
        var method = obj["method"]?.GetValue<string>();
        var p = obj["params"] as JsonObject;

        if (id == null) return null; // notification

        try
        {
            switch (method)
            {
                case "initialize":
                    return Ok(id, new JsonObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "Plugin_MCPServer", ["version"] = Version }
                    });
                case "ping":
                    return Ok(id, new JsonObject());
                case "tools/list":
                    return Ok(id, new JsonObject { ["tools"] = ToolList() });
                case "tools/call":
                    return Ok(id, CallTool(p?["name"]?.GetValue<string>(), p?["arguments"] as JsonObject));
                default:
                    return Error(id, -32601, "Method not found: " + method);
            }
        }
        catch (InvalidParamsException ex)
        {
            return Error(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            return Error(id, -32603, ex.Message);
        }
    }

    private static JsonObject Tool(string name, string desc, JsonObject props, params string[] required)
    {
        var req = new JsonArray();
        foreach (var r in required) req.Add(r);
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = desc,
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = req }
        };
    }

    private static JsonObject Prop(string type, string desc) => new() { ["type"] = type, ["description"] = desc };

    private static JsonArray ToolList() => new()
    {
        Tool("read_game_text",
            "Read buffered game output from DragonRealms. Returns lines with id greater than sinceId. To poll, pass the lastId from the previous response as sinceId. To wait for new output, use waitForPrompt or timeoutMs. truncated=true means lines were dropped before firstId.",
            new JsonObject
            {
                ["sinceId"] = Prop("integer", "Only return lines with id greater than this. Default 0."),
                ["maxLines"] = Prop("integer", "Maximum lines to return; the newest are kept. Clamped to 1-2000. Default: no limit."),
                ["source"] = Prop("string", "'text' (ParseText), 'xml' (ParseXML) or 'all'. Default 'text'."),
                ["window"] = Prop("string", "Text lines from this game window: 'main' (default) or a stream name such as 'inv' or 'logons'. XML lines are not filtered by window."),
                ["includeAllWindows"] = Prop("boolean", "Include text from every window, not only main. Default false."),
                ["waitForPrompt"] = Prop("boolean", "Wait for the next prompt after sinceId, then return. Adds promptReceived. Default false."),
                ["timeoutMs"] = Prop("integer", "How long to wait. With waitForPrompt, the wait for the prompt (default 5000). Otherwise, the wait for a matching new line (default 0, return now). Clamped to 0-60000.")
            }),
        Tool("send_command",
            "Send a command to the game as if typed by the user. By default waits for the game prompt that ends the reply and returns the reply lines, promptReceived and lastId. Commands are sent one at a time, so each reply belongs to its own command.",
            new JsonObject
            {
                ["command"] = Prop("string", "The command text to send."),
                ["timeoutMs"] = Prop("integer", "How long to wait for the prompt before returning what was received. 0 returns without waiting for the reply. Clamped to 0-60000. Default 5000."),
                ["waitForRoundtime"] = Prop("boolean", "Wait for roundtime to end before sending. Default true."),
                ["source"] = Prop("string", "Reply source: 'text', 'xml' or 'all'. Default 'text'."),
                ["window"] = Prop("string", "Text lines from this game window: 'main' (default) or a stream name such as 'inv'."),
                ["includeAllWindows"] = Prop("boolean", "Include reply text from every window, not only main. Default false.")
            },
            "command"),
        Tool("list_items",
            "Send an inventory command (for example 'INV LIST') and return the items it lists as {id, container, name}.",
            new JsonObject
            {
                ["command"] = Prop("string", "The inventory command to send."),
                ["timeoutMs"] = Prop("integer", "How long to wait for the prompt. Clamped to 0-60000. Default 5000.")
            },
            "command"),
        Tool("clear_game_text", "Clear the buffered game output. Not needed for normal use; poll with sinceId instead.", new JsonObject()),
        Tool("get_variable", "Get a Genie variable value by name, without '$'. Hand variables: lefthand, righthand, lefthandnoun, lefthandid, righthandnoun, righthandid. 'MCPServer.roundtime' returns the same seconds as get_status roundtime.",
            new JsonObject { ["name"] = Prop("string", "Variable name, for example lefthand.") }, "name"),
        Tool("get_status", "Get roundtime (seconds remaining), ready (true when roundtime is 0) and lastId. Preferred roundtime source; get_variable 'MCPServer.roundtime' returns the same value.", new JsonObject())
    };

    private JsonObject CallTool(string? name, JsonObject? args)
    {
        switch (name)
        {
            case "read_game_text":
                return ReadGameText(args);
            case "send_command":
                return SendCommandTool(args);
            case "list_items":
                return ListItemsTool(args);
            case "get_status":
                lock (_lock)
                {
                    var remaining = RoundtimeRemaining();
                    return TextResult(new JsonObject
                    {
                        ["roundtime"] = remaining,
                        ["ready"] = remaining == 0,
                        ["lastId"] = _nextId - 1
                    }.ToJsonString());
                }
            case "clear_game_text":
                lock (_lock) _buffer.Clear();
                return TextResult("Cleared");
            case "get_variable":
                {
                    var v = ArgString(args, "name");
                    if (string.IsNullOrWhiteSpace(v) || _host == null) return TextResult("name is required", true);
                    if (v == RoundtimeVariable)
                        lock (_lock) return TextResult(RoundtimeRemaining().ToString());
                    return TextResult(_host.get_Variable(v) ?? "");
                }
            default:
                return TextResult("Unknown tool: " + name, true);
        }
    }

    private JsonObject ReadGameText(JsonObject? args)
    {
        var sinceId = Math.Max(0, ArgLong(args, "sinceId") ?? 0);
        var maxLines = MaxLinesArg(args);
        var source = ArgSource(args);
        var window = WindowFilter(args);
        var waitForPrompt = ArgBool(args, "waitForPrompt") ?? false;
        var timeoutMs = TimeoutArg(args, waitForPrompt ? DefaultTimeoutMs : 0);
        lock (_lock)
        {
            bool? promptReceived = null;
            if (waitForPrompt)
                promptReceived = WaitForPromptLocked(sinceId, timeoutMs);
            else
                WaitForLinesLocked(sinceId, timeoutMs, source, window);

            var (lines, truncated, firstId) = Query(sinceId, maxLines, source, window);
            var sb = new StringBuilder(FormatLines(lines, source));
            if (truncated) sb.Append("truncated=true firstId=").Append(firstId).AppendLine();
            if (promptReceived is bool prompt) sb.Append("promptReceived=").Append(prompt ? "true" : "false").AppendLine();
            sb.Append("lastId=").Append(_nextId - 1);
            return TextResult(sb.ToString());
        }
    }

    private JsonObject SendCommandTool(JsonObject? args)
    {
        var cmd = ArgString(args, "command");
        if (string.IsNullOrWhiteSpace(cmd)) return TextResult("command is required", true);
        var host = _host;
        if (host == null) return TextResult("Host not initialized", true);
        var timeoutMs = TimeoutArg(args);
        var waitForRoundtime = ArgBool(args, "waitForRoundtime") ?? true;
        var source = ArgSource(args);
        var window = WindowFilter(args);
        return Serialized(() =>
        {
            var (baseline, promptReceived) = SendAndWaitForPrompt(host, cmd, timeoutMs, waitForRoundtime);
            lock (_lock)
            {
                var sb = new StringBuilder(FormatLines(Query(baseline, null, source, window).Lines, source));
                sb.Append("promptReceived=").Append(promptReceived ? "true" : "false").AppendLine();
                sb.Append("lastId=").Append(_nextId - 1);
                return TextResult(sb.ToString());
            }
        });
    }

    private JsonObject ListItemsTool(JsonObject? args)
    {
        var cmd = ArgString(args, "command");
        if (string.IsNullOrWhiteSpace(cmd)) return TextResult("command is required", true);
        var host = _host;
        if (host == null) return TextResult("Host not initialized", true);
        var timeoutMs = TimeoutArg(args);
        return Serialized(() =>
        {
            var (baseline, promptReceived) = SendAndWaitForPrompt(host, cmd, timeoutMs, false);
            lock (_lock)
            {
                var items = new JsonArray();
                foreach (var line in Query(baseline, null, "xml", null).Lines)
                    foreach (Match m in ItemRegex.Matches(line.Text))
                        items.Add(new JsonObject
                        {
                            ["id"] = long.Parse(m.Groups[1].Value),
                            ["container"] = long.Parse(m.Groups[2].Value),
                            ["name"] = WebUtility.HtmlDecode(m.Groups[3].Value)
                        });
                return TextResult(new JsonObject
                {
                    ["items"] = items,
                    ["promptReceived"] = promptReceived,
                    ["lastId"] = _nextId - 1
                }.ToJsonString());
            }
        });
    }

    private static long? ArgLong(JsonObject? args, string name)
    {
        var node = args?[name];
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<long>(out var result)) return result;
        throw new InvalidParamsException($"'{name}' must be an integer.");
    }

    private static string? ArgString(JsonObject? args, string name)
    {
        var node = args?[name];
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<string>(out var result)) return result;
        throw new InvalidParamsException($"'{name}' must be a string.");
    }

    private static bool? ArgBool(JsonObject? args, string name)
    {
        var node = args?[name];
        if (node == null) return null;
        if (node is JsonValue value && value.TryGetValue<bool>(out var result)) return result;
        throw new InvalidParamsException($"'{name}' must be a boolean.");
    }

    private static string ArgSource(JsonObject? args)
    {
        var source = ArgString(args, "source") ?? "text";
        if (source is not ("text" or "xml" or "all"))
            throw new InvalidParamsException("'source' must be 'text', 'xml' or 'all'.");
        return source;
    }

    private static int? MaxLinesArg(JsonObject? args) =>
        ArgLong(args, "maxLines") is long n ? (int)Math.Clamp(n, 1, MaxBufferLines) : null;

    private static int TimeoutArg(JsonObject? args, int fallback = DefaultTimeoutMs) =>
        (int)Math.Clamp(ArgLong(args, "timeoutMs") ?? fallback, 0, MaxTimeoutMs);

    private sealed record GameLine(long Id, DateTime Time, string Source, string? Window, string Text);

    private sealed class InvalidParamsException(string message) : Exception(message);

    private static JsonObject TextResult(string text, bool isError = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = isError
    };

    private static JsonObject Ok(JsonNode id, JsonNode result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result
    };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };
}
