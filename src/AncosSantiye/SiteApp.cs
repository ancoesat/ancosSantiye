using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AncosSantiye.Actions;
using AncosSantiye.Adapters;
using Microsoft.Extensions.FileProviders;
using AncosSantiye.Events;
using AncosSantiye.Profiles;
using AncosSantiye.Store;

namespace AncosSantiye;

/// <summary>Builds the web app. Tests call this with their own data folder and port 0.</summary>
public static class SiteApp
{
    /// <summary>Thrown when the profile or its skin cannot be used. Program prints the message and exits.</summary>
    public sealed class SetupException(string message) : Exception(message);

    public static WebApplication Build(string[] args, string? dataDirectory = null, string? urls = null, Profile? profile = null)
    {
        // Content root is the app folder, not the current directory: an installed tool runs from anywhere.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        // Loopback only. `--urls` may change the port, never the host: with actions on, a LAN address
        // would let any machine on the network read the token and commit.
        var configuredUrls = urls ?? builder.Configuration["urls"];
        var serverUrls = string.IsNullOrEmpty(configuredUrls) ? ServerOptions.DefaultUrl : configuredUrls;
        foreach (var url in serverUrls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host is not ("127.0.0.1" or "localhost"))
            {
                throw new SetupException($"Only loopback addresses are allowed (127.0.0.1, localhost): {url}");
            }

            if (uri.Port != 0 && PortInUse(uri.Port))
            {
                throw new SetupException(
                    $"Port {uri.Port} is already in use. If ancos-santiye is already running, just open http://127.0.0.1:{uri.Port}. " +
                    "Otherwise stop the program that holds the port.");
            }
        }

        builder.WebHost.UseUrls(serverUrls);

        // DNS rebinding guard, set in code so it never depends on a config file being found.
        builder.Services.Configure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(o =>
            o.AllowedHosts = ["127.0.0.1", "localhost"]);

        builder.Services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.DefaultIgnoreCondition = EventJson.Options.DefaultIgnoreCondition);

        if (profile is null)
        {
            var (loaded, error) = Profile.Load(builder.Configuration["profile"]);
            profile = loaded ?? throw new SetupException(error!);
        }

        var skinRoot = profile.SkinPath ?? Path.Combine(builder.Environment.ContentRootPath, "skins", profile.Skin);
        if (!File.Exists(Path.Combine(skinRoot, "skin.json")))
        {
            throw new SetupException($"Skin not found: {skinRoot} has no skin.json");
        }

        var repos = new List<string>();
        foreach (var repo in profile.ActionsEnabled ? profile.Actions!.Repos! : [])
        {
            var full = Path.GetFullPath(repo);
            if (!Directory.Exists(Path.Combine(full, ".git")) && !File.Exists(Path.Combine(full, ".git")))
            {
                throw new SetupException($"actions.repos: not a git repo: {full}");
            }

            repos.Add(full);
        }

        var log = new EventLog(dataDirectory ?? builder.Configuration["Santiye:DataDir"] ?? EventLog.DefaultDirectory);
        var hub = new SiteHub(log);
        builder.Services.AddSingleton(log);
        builder.Services.AddSingleton(hub);
        builder.Services.AddSingleton<StatusLineFeed>();
        // One GET to GitHub at start and every 12 hours; off with "updateCheck": false in the profile,
        // or Santiye:UpdateCheck=false (the tests do that, so they never touch the network).
        var checkUpdates = profile.UpdateCheck && builder.Configuration["Santiye:UpdateCheck"] != "false";
        builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromMinutes(2) });
        builder.Services.AddSingleton<Updates.UpdateCheck>();
        if (checkUpdates)
        {
            builder.Services.AddHostedService(sp => sp.GetRequiredService<Updates.UpdateCheck>());
        }
        if (profile.FolderLane is { } lane)
        {
            builder.Services.AddSingleton(lane);
            builder.Services.AddHostedService<FolderLane>();
        }

        var app = builder.Build();

        // A status file the profile no longer watches can never clear its gates, so its old folder
        // events stay out of the replay. They are still in the log.
        var folder = profile.FolderLane;
        var skipped = hub.Load(
            DateOnly.FromDateTime(DateTime.UtcNow),
            e => e.Source != Sources.Folder || folder?.Watches(e.Project) == true);
        if (skipped > 0)
        {
            app.Logger.LogWarning("Skipped {Count} unreadable lines in today's event log", skipped);
        }

        // The page lives next to the app. The active skin (built in or the profile's own folder) is always at /skin.
        // no-cache: the browser may keep a file but must ask first (a cheap 304). Without it, a browser
        // guesses a cache time and, after an update, mixes new HTML with an old stylesheet or script.
        static void Revalidate(Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext c) => c.Context.Response.Headers.CacheControl = "no-cache";
        app.UseDefaultFiles();
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = Revalidate });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(Path.GetFullPath(skinRoot)),
            RequestPath = "/skin",
            OnPrepareResponse = Revalidate,
        });

        // What the page may show. The token is only here when actions are on, and only this page can read it:
        // another site gets no CORS header, and the host filter stops DNS rebinding.
        var guard = ActionGuard.Create();
        // The setup buttons get a door of their own: their token never opens commit and push, and the other way round.
        var setupGuard = ActionGuard.Create();
        var actions = profile.ActionsEnabled ? new GitActions(repos) : null;
        app.MapGet("/config", () => TypedResults.Ok(actions is null
            ? new { actionsEnabled = false, repos = (IReadOnlyList<string>)[], token = (string?)null, setupToken = setupGuard.Token }
            : new { actionsEnabled = true, repos = actions.Names, token = (string?)guard.Token, setupToken = setupGuard.Token }));

        if (actions is not null)
        {
            MapActions(app, actions, guard);
        }

        app.MapGet("/health", () => TypedResults.Ok(new { status = "ok" }));
        // One project at a time. Without ?project the most recently active project is used.
        app.MapGet("/projects", (SiteHub h) => TypedResults.Ok(h.Projects));
        app.MapGet("/state", (SiteHub h, string? project) => TypedResults.Ok(h.StateOf(project)));
        app.MapGet("/activity", (SiteHub h, string? project) => TypedResults.Ok(h.RecentOf(project)));

        // Which AI tools are on this machine and how far each is connected. Read only.
        // Santiye:Home lets tests point this (and connect) at a temp folder instead of the real home.
        var customHome = builder.Configuration["Santiye:Home"];
        var home = customHome ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claudeConfigDir = builder.Configuration["Santiye:ClaudeConfigDir"]
            ?? (customHome is null ? Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") : null);
        app.MapGet("/diagnose", (SiteHub h, HttpRequest request) =>
            TypedResults.Ok(Setup.Diagnose.Detect(home, Environment.GetEnvironmentVariable("PATH"), ServerOptions.DefaultUrl, claudeConfigDir)
                .Select(r => r.Id switch
                {
                    "claude-code" => r with { LastEvent = h.LastEventFrom(Sources.ClaudeCode) },
                    "agy" => r with { LastEvent = h.LastEventFrom(Sources.Agy) },
                    "opencode" => r with { LastEvent = h.LastEventFrom(Sources.OpenCode) },
                    _ => r,
                })));

        MapSetup(app, setupGuard, home, claudeConfigDir);
        MapUpdates(app, setupGuard, checkUpdates, args);
        app.MapGet("/events", (SiteHub h, string? project, CancellationToken ct) => TypedResults.ServerSentEvents(Stream(h, project, ct)));

        // Claude Code hooks. Answer at once: an HTTP hook blocks Claude Code until it returns.
        app.MapPost("/hooks/claude", async (HttpRequest request, SiteHub h, CancellationToken ct) =>
        {
            if (LocalOnly.Reject(request) is { } rejected)
            {
                return rejected;
            }

            using var body = await ReadJson(request, ct);
            if (body is null)
            {
                return TypedResults.BadRequest();
            }

            var at = DateTimeOffset.UtcNow;
            if (ClaudeHookMapper.Map(body.RootElement, at) is { } e)
            {
                h.Publish(e);
            }

            // A job left running in the background is a worker of its own; TaskStop sends it away.
            if ((ClaudeHookMapper.BackgroundJob(body.RootElement, at) ?? ClaudeHookMapper.JobStopped(body.RootElement, at)) is { } job)
            {
                h.Publish(job);
            }

            foreach (var finished in ClaudeHookMapper.JobsFinished(body.RootElement, at))
            {
                h.Publish(finished);
            }

            return TypedResults.NoContent();
        });

        // agy hooks, through `ancos-santiye hook --from agy --event <name>` (agy only runs commands).
        app.MapPost("/hooks/agy", async (HttpRequest request, SiteHub h, string? @event, CancellationToken ct) =>
        {
            if (LocalOnly.Reject(request) is { } rejected)
            {
                return rejected;
            }

            using var body = await ReadJson(request, ct);
            if (body is null)
            {
                return TypedResults.BadRequest();
            }

            if (AgyHookMapper.Map(@event, body.RootElement, DateTimeOffset.UtcNow) is { } e)
            {
                h.Publish(e);
            }

            return TypedResults.NoContent();
        });

        // Our OpenCode plugin (Setup/Connectors.cs).
        app.MapPost("/hooks/opencode", async (HttpRequest request, SiteHub h, CancellationToken ct) =>
        {
            if (LocalOnly.Reject(request) is { } rejected)
            {
                return rejected;
            }

            using var body = await ReadJson(request, ct);
            if (body is null)
            {
                return TypedResults.BadRequest();
            }

            if (OpenCodeMapper.Map(body.RootElement, DateTimeOffset.UtcNow) is { } e)
            {
                h.Publish(e);
            }

            return TypedResults.NoContent();
        });

        app.MapPost("/feeds/statusline", async (HttpRequest request, SiteHub h, StatusLineFeed feed, CancellationToken ct) =>
        {
            if (LocalOnly.Reject(request) is { } rejected)
            {
                return rejected;
            }

            using var body = await ReadJson(request, ct);
            if (body is null)
            {
                return TypedResults.BadRequest();
            }

            if (feed.Map(body.RootElement, DateTimeOffset.UtcNow) is { } e)
            {
                h.Publish(e);
            }

            return TypedResults.NoContent();
        });

        return app;
    }

    /// <summary>A one line answer instead of Kestrel's stack trace when a second copy starts.</summary>
    private static bool PortInUse(int port)
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port) { ExclusiveAddressUse = OperatingSystem.IsWindows() };
        try
        {
            probe.Start();
            return false;
        }
        catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.AddressAlreadyInUse)
        {
            return true;
        }
        finally
        {
            probe.Stop();
        }
    }

    private sealed record ToolRequest(string? Tool);

    /// <summary>
    /// Connect and disconnect buttons of the setup page. They write other tools' config files, so they need
    /// the page's own Origin, JSON and a token of their own from /config (no CORS, host filter); agents are
    /// kept away from /config and /setup/* by the deny list (README). What gets written always points at
    /// <see cref="ServerOptions.DefaultUrl"/>, like the CLI: never at the request's Host, which a caller picks.
    /// </summary>
    private static void MapSetup(WebApplication app, ActionGuard guard, string home, string? claudeConfigDir)
    {
        foreach (var (path, connect) in new[] { ("/setup/connect", true), ("/setup/disconnect", false) })
        {
            app.MapPost(path, async (HttpRequest request, CancellationToken ct) =>
            {
                if (guard.Reject(request) is { } rejected)
                {
                    return rejected;
                }

                if (await Read<ToolRequest>(request, ct) is not { Tool: { } tool }
                    || Setup.Connect.Run(tool, connect, home, ServerOptions.DefaultUrl, DateTimeOffset.Now, claudeConfigDir) is not { } result)
                {
                    return TypedResults.BadRequest(new { ok = false, message = "Unknown tool." });
                }

                return result.Error is { } error
                    ? TypedResults.BadRequest(new { ok = false, message = error })
                    : TypedResults.Ok(new
                    {
                        ok = true,
                        message = result.Changed ? (connect ? "Connected." : "Disconnected.") : "Nothing to change.",
                        backup = result.BackupPath?.Replace(home, "~", StringComparison.Ordinal),
                    });
            });
        }
    }

    /// <summary>
    /// The version on the page and the page's Update link. The update itself sits behind the setup door:
    /// it downloads only this repo's release package, checks GitHub's SHA-256, then the server hands over
    /// to the update script and stops. The script installs and starts the server again with the same arguments.
    /// </summary>
    private static void MapUpdates(WebApplication app, ActionGuard guard, bool checkUpdates, string[] args)
    {
        app.MapGet("/version", (Updates.UpdateCheck check) => TypedResults.Ok(new
        {
            current = Updates.Releases.Display(Updates.Releases.Current),
            checks = checkUpdates,
            checkedAt = check.CheckedAt,
            latest = check.Newer is { } newer ? Updates.Releases.Display(newer.Version) : null,
            notes = check.Newer?.PageUrl,
        }));

        var busy = 0;
        app.MapPost("/setup/update", async (HttpRequest request, Updates.UpdateCheck check, HttpClient http, IHostApplicationLifetime life, CancellationToken ct) =>
        {
            if (guard.Reject(request) is { } rejected)
            {
                return rejected;
            }

            if (check.Newer is not { } release)
            {
                return TypedResults.BadRequest(new { ok = false, message = "There is no newer version to install." });
            }

            if (Interlocked.Exchange(ref busy, 1) == 1)
            {
                return TypedResults.Conflict(new { ok = false, message = "An update is already running." });
            }

            var (dir, error) = await Updates.Updater.Download(http, release, ct);
            if (dir is null)
            {
                Interlocked.Exchange(ref busy, 0);
                return TypedResults.BadRequest(new { ok = false, message = error });
            }

            Updates.Updater.Launch(new Updates.UpdatePlan(dir, release.Version, Environment.ProcessId, Environment.CurrentDirectory, args));

            // Answer first, then stop, so the page hears that the update started.
            _ = Task.Delay(TimeSpan.FromSeconds(1)).ContinueWith(_ => life.StopApplication(), TaskScheduler.Default);
            return TypedResults.Ok(new { ok = true, message = $"Installing {Updates.Releases.Display(release.Version)}. The site is back in a minute." });
        });
    }

    private sealed record RepoRequest(int Repo);

    private sealed record CommitRequest(int Repo, string[]? Paths, string? Message);

    /// <summary>Commit and push. Only mapped when the profile turns actions on: otherwise these paths are 404.</summary>
    private static void MapActions(WebApplication app, GitActions actions, ActionGuard guard)
    {
        app.MapPost("/actions/status", async (HttpRequest request, CancellationToken ct) =>
        {
            if (guard.Reject(request) is { } rejected)
            {
                return rejected;
            }

            if (await Read<RepoRequest>(request, ct) is not { } body || actions.RepoAt(body.Repo) is not { } repo)
            {
                return TypedResults.BadRequest(new { ok = false, message = "Unknown repo." });
            }

            return await actions.Status(repo) is { } files
                ? TypedResults.Ok(new { ok = true, files })
                : TypedResults.BadRequest(new { ok = false, message = "git status failed in this folder." });
        });

        app.MapPost("/actions/commit", async (HttpRequest request, SiteHub hub, CancellationToken ct) =>
        {
            if (guard.Reject(request) is { } rejected)
            {
                return rejected;
            }

            if (await Read<CommitRequest>(request, ct) is not { } body)
            {
                return TypedResults.BadRequest(new { ok = false, message = "Bad request." });
            }

            return Answer(await actions.Commit(body.Repo, body.Paths, body.Message, DateTimeOffset.UtcNow), hub);
        });

        app.MapPost("/actions/push", async (HttpRequest request, SiteHub hub, CancellationToken ct) =>
        {
            if (guard.Reject(request) is { } rejected)
            {
                return rejected;
            }

            if (await Read<RepoRequest>(request, ct) is not { } body)
            {
                return TypedResults.BadRequest(new { ok = false, message = "Bad request." });
            }

            return Answer(await actions.Push(body.Repo, DateTimeOffset.UtcNow), hub);
        });
    }

    private static IResult Answer(ActionOutcome? outcome, SiteHub hub)
    {
        if (outcome is null)
        {
            return TypedResults.Conflict(new { ok = false, message = "Another git action is running. Try again in a moment." });
        }

        if (outcome.Event is { } e)
        {
            hub.Publish(e);
        }

        return outcome.Ok
            ? TypedResults.Ok(new { ok = true, message = outcome.Message })
            : TypedResults.BadRequest(new { ok = false, message = outcome.Message });
    }

    private static async Task<T?> Read<T>(HttpRequest request, CancellationToken ct)
        where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(request.Body, EventJson.Options, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<JsonDocument?> ReadJson(HttpRequest request, CancellationToken ct)
    {
        try
        {
            return await JsonDocument.ParseAsync(request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>First a "snapshot" of one project, then every new "event" of every project as it happens.</summary>
    private static async IAsyncEnumerable<SseItem<object>> Stream(
        SiteHub hub,
        string? project,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var subscription = hub.Subscribe(project);
        yield return new SseItem<object>(subscription.Snapshot, "snapshot");

        await foreach (var e in subscription.Reader.ReadAllAsync(ct))
        {
            yield return new SseItem<object>(e, "event");
        }
    }
}
