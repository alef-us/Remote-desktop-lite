using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RemoteDesktop.Protocol;

namespace RemoteDesktop.Signaling;

public static class SignalingApplication
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (string.IsNullOrEmpty(builder.Configuration["urls"])) builder.WebHost.UseUrls("https://localhost:7443");
        configure?.Invoke(builder);
        var ownerToken = builder.Configuration["RDL_OWNER_TOKEN"];
        if (!SignalingProtocol.ValidToken(ownerToken))
            throw new InvalidOperationException("RDL_OWNER_TOKEN must be a random 64-character hexadecimal secret.");
        byte[] ownerHash = SignalingProtocol.TokenHash(ownerToken!);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<RoomStore>();
        builder.Services.AddSingleton<DeviceRoutes>();
        builder.Services.AddSingleton<IceCredentials>();
        builder.Services.AddHostedService(services => services.GetRequiredService<RoomStore>());
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddFixedWindowLimiter("signaling", limiter =>
            {
                limiter.PermitLimit = 120;
                limiter.Window = TimeSpan.FromMinutes(1);
                limiter.QueueLimit = 0;
            });
        });
        var app = builder.Build();
        _ = app.Services.GetRequiredService<IceCredentials>();
        app.Use(async (context, next) =>
        {
            var size = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (size is { IsReadOnly: false }) size.MaxRequestBodySize = SignalingProtocol.MaxMessageBytes;
            await next(context);
        });
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            if (!context.Request.IsHttps) { context.Response.StatusCode = 400; return; }
            await next(context);
        });
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(15),
            KeepAliveTimeout = TimeSpan.FromSeconds(10)
        });
        app.UseRateLimiter();
        app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
        app.MapPost("/api/rooms", (HttpContext context, RoomStore store) =>
        {
            if (!SignalingProtocol.Matches(Bearer(context), ownerHash)) return Results.Unauthorized();
            var ticket = store.Create();
            return ticket is null ? Results.StatusCode(503) : Results.Ok(ticket);
        }).RequireRateLimiting("signaling");
        app.MapPost("/api/devices", (HttpContext context, DeviceRegistration registration, DeviceRoutes routes) =>
        {
            if (!SignalingProtocol.Matches(Bearer(context), ownerHash)) return Results.Unauthorized();
            try
            {
                var ticket = routes.Register(registration);
                return ticket == null ? Results.StatusCode(503) : Results.Ok(ticket);
            }
            catch (DeviceAuthenticationException) { return Results.BadRequest(); }
        }).RequireRateLimiting("signaling");
        app.MapPost("/api/devices/{id}/challenge", (string id, RoutingRequest request, DeviceRoutes routes) =>
        {
            try
            {
                var challenge = routes.ChallengeFor(id, request.PublicKey);
                return challenge == null ? Results.StatusCode(403) : Results.Ok(challenge);
            }
            catch (DeviceAuthenticationException) { return Results.BadRequest(); }
        }).RequireRateLimiting("signaling");
        app.MapPost("/api/devices/{id}/connect", (string id, RoutingProof proof, DeviceRoutes routes) =>
        {
            try
            {
                var route = routes.Resolve(id, proof);
                return route == null ? Results.StatusCode(403) : Results.Ok(route);
            }
            catch (DeviceAuthenticationException) { return Results.StatusCode(403); }
        }).RequireRateLimiting("signaling");
        app.MapGet("/api/rooms/{id}/{role}/ice", (string id, string role, HttpContext context,
            RoomStore store, IceCredentials ice) =>
        {
            var room = store.Find(id);
            if (room is null) return Results.StatusCode(410);
            if (!room.Authenticate(role, Bearer(context))) return Results.Unauthorized();
            return Results.Ok(ice.Issue(id, role));
        }).RequireRateLimiting("signaling");
        app.Map("/api/rooms/{id}/{role}", RouteAsync).RequireRateLimiting("signaling");
        return app;
    }

    private static string? Bearer(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : null;
    }

    private static async Task RouteAsync(HttpContext context, RoomStore store, ILoggerFactory loggerFactory)
    {
        string id = context.Request.RouteValues["id"]?.ToString() ?? "";
        string role = context.Request.RouteValues["role"]?.ToString() ?? "";
        var room = store.Find(id);
        if (room is null) { context.Response.StatusCode = 410; return; }
        if (!room.Authenticate(role, Bearer(context))) { context.Response.StatusCode = 401; return; }
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        if (!room.TryReserve(role, out var pair)) { context.Response.StatusCode = 409; return; }
        var logger = loggerFactory.CreateLogger("Signaling");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, pair.Lifetime.Token);
        try
        {
            using var signal = new WebSocketSignaling(await context.WebSockets.AcceptWebSocketAsync());
            room.Attach(pair, role, signal);
            await pair.Ready.Task.WaitAsync(lifetime.Token);
            var peer = role == "host" ? pair.Viewer! : pair.Host!;
            long window = Environment.TickCount64;
            int messages = 0;
            while (true)
            {
                var message = await signal.ReceiveAsync(lifetime.Token);
                if (Environment.TickCount64 - window >= 1000) { window = Environment.TickCount64; messages = 0; }
                if (++messages > 100) throw new InvalidDataException("Signaling message rate exceeded.");
                if (!Allowed(role, message.Kind)) throw new InvalidDataException("Signaling role violation.");
                if (message.Kind == "active") room.Activate(pair);
                using var sendTimeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                sendTimeout.CancelAfter(TimeSpan.FromSeconds(3));
                await peer.SendAsync(message.Kind, message.Payload, sendTimeout.Token);
                if (message.Kind == "disconnect") { room.Revoke(); break; }
                if (message.Kind == "denied") break;
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (OperationCanceledException) { logger.LogWarning("Signaling send timed out."); }
        catch (Exception ex) when (ex is IOException or JsonException or System.Net.WebSockets.WebSocketException)
        {
            logger.LogWarning("Signaling connection ended with {ErrorType}.", ex.GetType().Name);
        }
        finally { room.Detach(pair); }
    }

    private static bool Allowed(string role, string kind) =>
        kind is "ice" or "ping" or "pong" or "disconnect" ||
        (role == "host" && kind is "grant" or "offer" or "active" or "denied" or "challenge" or
            "host-proof" or "host-pair" or "pair-complete" or "pair-ready" or "signed-offer") ||
        (role == "viewer" && kind is "hello" or "answer" or "identity" or "viewer-proof" or "viewer-pair" or "viewer-complete" or "signed-answer");
}
