using System.Text.Json.Nodes;
using AncosSantiye.Adapters;

namespace AncosSantiye.Setup;

/// <summary>
/// Antigravity CLI (agy) hooks in the user-level <c>~/.gemini/config/hooks.json</c>, so every agy run on this
/// machine reports, in any folder. Only our own top-level key is written; the user's hooks stay as they are.
/// Same safety as the Claude Code installer: backup first, refuse a file it cannot fully read.
/// </summary>
public static class AgyHooks
{
    public const string Key = "ancos-santiye";

    /// <summary>Seconds. agy waits for a hook, so keep it short; the command itself gives up after 1.5 s.</summary>
    public const int TimeoutSeconds = 5;

    public static string PathIn(string home) => Path.Combine(home, ".gemini", "config", "hooks.json");

    public static string Command(string eventName) => $"{HookInstaller.HookCommand} --from agy --event {eventName}";

    public static JsonObject Entry()
    {
        var entry = new JsonObject();
        foreach (var name in AgyHookMapper.Events)
        {
            var handler = new JsonObject { ["type"] = "command", ["command"] = Command(name), ["timeout"] = TimeoutSeconds };
            if (AgyHookMapper.ToolEvents.Contains(name))
            {
                // PreToolUse and PostToolUse take matcher groups; the other events take flat handlers.
                entry[name] = new JsonArray(new JsonObject { ["matcher"] = ".*", ["hooks"] = new JsonArray(handler) });
            }
            else
            {
                entry[name] = new JsonArray(handler);
            }
        }

        return entry;
    }

    public static HookInstaller.Result Install(string path, DateTimeOffset now)
    {
        var (root, error) = HookInstaller.Load(path);
        if (root is null)
        {
            return new HookInstaller.Result(false, null, error);
        }

        if (JsonNode.DeepEquals(root[Key], Entry()))
        {
            return new HookInstaller.Result(false, null, null);
        }

        root[Key] = Entry();
        return HookInstaller.Save(path, root, now);
    }

    public static HookInstaller.Result Uninstall(string path, DateTimeOffset now)
    {
        if (!File.Exists(path))
        {
            return new HookInstaller.Result(false, null, null);
        }

        var (root, error) = HookInstaller.Load(path);
        if (root is null)
        {
            return new HookInstaller.Result(false, null, error);
        }

        return root.Remove(Key) ? HookInstaller.Save(path, root, now) : new HookInstaller.Result(false, null, null);
    }

    /// <summary>Connected, partly (ours is there but out of date), not connected, or a note why it can't tell.</summary>
    public static (string Status, IReadOnlyList<string> Notes) Check(string home)
    {
        var path = PathIn(home);
        if (!File.Exists(path))
        {
            return (ToolStatus.NotConnected, ["No ~/.gemini/config/hooks.json yet. Run: ancos-santiye connect agy"]);
        }

        var (root, _) = HookInstaller.Load(path);
        return root switch
        {
            null => (ToolStatus.NotConnected, ["~/.gemini/config/hooks.json is not plain JSON, so it cannot be checked."]),
            _ when JsonNode.DeepEquals(root[Key], Entry()) => (ToolStatus.Connected, ["Hooks in ~/.gemini/config/hooks.json (every folder)."]),
            _ when root[Key] is not null => (ToolStatus.Partly, ["Our hooks are from another version. Run: ancos-santiye connect agy"]),
            _ => (ToolStatus.NotConnected, ["Run: ancos-santiye connect agy"]),
        };
    }
}

/// <summary>
/// A small OpenCode plugin in the user-level plugin folder, so the terminal and the desktop app both load it.
/// We own the whole file and mark its first line; a file without our mark is never overwritten or deleted.
/// </summary>
public static class OpenCodePlugin
{
    public const string Mark = "// ancos-santiye plugin";

    public static string PathIn(string home) => Path.Combine(home, ".config", "opencode", "plugins", "ancos-santiye.js");

    /// <summary>
    /// Sends only: the event kind, session id, project folder name, tool name, a file's last segment, the
    /// short description of a bash or task call, and todo titles with their status. Never arguments, commands or output.
    /// Written for OpenCode v2's object plugin format (<c>{ id, setup }</c>).
    /// </summary>
    public static string Source(string baseUrl) => $$"""
        {{Mark}} (written by `ancos-santiye connect opencode`, removed by `ancos-santiye disconnect opencode`)
        // Tells the local ancosSantiye site what OpenCode is doing: tool names, file names, todo titles. Nothing else.
        const URL = {{System.Text.Json.JsonSerializer.Serialize(baseUrl.TrimEnd('/') + "/hooks/opencode")}};
        const last = (p) => (typeof p === "string" ? p.split(/[\\/]/).filter(Boolean).pop() : undefined);
        const cut = (s) => (typeof s === "string" ? s.split("\n")[0].slice(0, 60) : undefined);
        const send = (body) => {
          try {
            fetch(URL, { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) }).catch(() => {});
          } catch {}
        };
        const sessionOf = (p) => (p && (p.sessionID || p.sessionId || (p.info && p.info.id))) || undefined;

        export default {
          id: "ancos-santiye",
          async setup(ctx = {}) {
            const project = last((ctx.location && ctx.location.directory) || ctx.directory || ctx.worktree);
            if (ctx.tool && typeof ctx.tool.hook === "function") {
              await ctx.tool.hook("execute.before", async (event) => {
                const input = (event && event.input) || {};
                // The description is the agent's own short label for a command or a helper. Other tools' args stay here.
                const description = event.tool === "bash" || event.tool === "task" ? cut(input.description) : undefined;
                send({ kind: "tool.start", project, session: event.sessionID, tool: event.tool,
                       file: last(input.filePath || input.path), description });
              });
              await ctx.tool.hook("execute.after", async (event) => {
                const kind = event && event.status === "error" ? "tool.fail" : "tool.end";
                send({ kind, project, session: event.sessionID, tool: event.tool });
              });
            }

            const ac = new AbortController();
            if (ctx.event && typeof ctx.event.subscribe === "function") {
              void (async () => {
                try {
                  const stream = await ctx.event.subscribe({ signal: ac.signal });
                  for await (const event of stream) {
                    const p = (event && (event.data || event.properties)) || {};
                    const session = sessionOf(p);
                    if (!session) continue;
                    if (event.type === "session.created") send({ kind: "agent.start", project, session });
                    else if (event.type === "session.idle" || event.type === "session.execution.succeeded" || event.type === "session.execution.failed") {
                      send({ kind: "turn.stop", project, session });
                    } else if (event.type === "session.deleted") send({ kind: "agent.stop", project, session });
                    else if (event.type === "todo.updated" && Array.isArray(p.todos)) {
                      const todos = p.todos.slice(0, 12).map((t) => ({ content: cut(t.content), status: t.status }));
                      send({ kind: "tool.start", project, session, tool: "todowrite", todos });
                      send({ kind: "tool.end", project, session, tool: "todowrite" });
                    }
                  }
                } catch {}
              })();
            }

            return () => ac.abort();
          },
        };

        """;

    public static HookInstaller.Result Install(string path, string baseUrl)
    {
        var source = Source(baseUrl);
        if (File.Exists(path))
        {
            var current = File.ReadAllText(path);
            if (!current.StartsWith(Mark, StringComparison.Ordinal))
            {
                return new HookInstaller.Result(false, null, $"{path} exists and was not written by ancosSantiye. Nothing was changed.");
            }

            if (current == source)
            {
                return new HookInstaller.Result(false, null, null);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, source);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp); // no-op after the move
        }

        return new HookInstaller.Result(true, null, null);
    }

    public static HookInstaller.Result Uninstall(string path)
    {
        if (!File.Exists(path))
        {
            return new HookInstaller.Result(false, null, null);
        }

        if (!File.ReadAllText(path).StartsWith(Mark, StringComparison.Ordinal))
        {
            return new HookInstaller.Result(false, null, $"{path} was not written by ancosSantiye. Nothing was changed.");
        }

        File.Delete(path);
        return new HookInstaller.Result(true, null, null);
    }

    public static (string Status, IReadOnlyList<string> Notes) Check(string home, string baseUrl)
    {
        var path = PathIn(home);
        if (!File.Exists(path))
        {
            return (ToolStatus.NotConnected, ["Run: ancos-santiye connect opencode"]);
        }

        var text = File.ReadAllText(path);
        return text == Source(baseUrl)
            ? (ToolStatus.Connected, ["Plugin in ~/.config/opencode/plugins (terminal and desktop app). Restart OpenCode once after connecting."])
            : text.StartsWith(Mark, StringComparison.Ordinal)
                ? (ToolStatus.Partly, ["Our plugin is from another version or address. Run: ancos-santiye connect opencode"])
                : (ToolStatus.NotConnected, ["~/.config/opencode/plugins/ancos-santiye.js is someone else's file, so it is left alone."]);
    }
}

/// <summary>The three tools ancosSantiye can connect to, behind one door for the CLI and the setup page.</summary>
public static class Connect
{
    public static readonly IReadOnlyList<string> Tools = ["claude-code", "agy", "opencode"];

    /// <summary>Null for a tool we cannot connect to. A file that cannot be read or written is an error, not a crash.</summary>
    public static HookInstaller.Result? Run(string tool, bool connect, string home, string baseUrl, DateTimeOffset now, string? claudeConfigDir = null)
    {
        // .NET gives "" when HOME is unset or missing; Path.Combine would then write into the current folder.
        if (!Path.IsPathRooted(home) || !Directory.Exists(home))
        {
            return Tools.Contains(tool) ? new HookInstaller.Result(false, null, $"Home folder not found ('{home}'). Nothing was changed.") : null;
        }

        try
        {
            return Unguarded(tool, connect, home, baseUrl, now, claudeConfigDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HookInstaller.Result(false, null, $"{ex.Message} Nothing was changed.");
        }
    }

    private static HookInstaller.Result? Unguarded(string tool, bool connect, string home, string baseUrl, DateTimeOffset now, string? claudeConfigDir)
    {
        return (tool, connect) switch
        {
            ("claude-code", true) => RunClaudeAll(home, claudeConfigDir, baseUrl, connect: true, now),
            ("claude-code", false) => RunClaudeAll(home, claudeConfigDir, baseUrl, connect: false, now),
            ("agy", true) => AgyHooks.Install(AgyHooks.PathIn(home), now),
            ("agy", false) => AgyHooks.Uninstall(AgyHooks.PathIn(home), now),
            ("opencode", true) => OpenCodePlugin.Install(OpenCodePlugin.PathIn(home), baseUrl),
            ("opencode", false) => OpenCodePlugin.Uninstall(OpenCodePlugin.PathIn(home)),
            _ => null,
        };
    }

    private static HookInstaller.Result RunClaudeAll(string home, string? claudeConfigDir, string baseUrl, bool connect, DateTimeOffset now)
    {
        var dirs = HookInstaller.ConfigDirs(home, claudeConfigDir, includeDefault: connect);
        if (dirs.Count == 0)
        {
            dirs = [Path.Combine(home, ".claude")];
        }

        var changed = false;
        var statusLineKept = false;
        string? backup = null;
        var errors = new List<string>();
        foreach (var dir in dirs)
        {
            var settings = Path.Combine(dir, "settings.json");
            var r = connect ? HookInstaller.Install(settings, baseUrl, now) : HookInstaller.Uninstall(settings, baseUrl, now);
            changed |= r.Changed;
            statusLineKept |= r.StatusLineKept;
            backup ??= r.BackupPath;
            if (r.Error is { } error)
            {
                errors.Add(error);
            }
        }

        return new HookInstaller.Result(changed, backup, errors.Count > 0 ? string.Join(" ", errors) : null, statusLineKept);
    }
}
