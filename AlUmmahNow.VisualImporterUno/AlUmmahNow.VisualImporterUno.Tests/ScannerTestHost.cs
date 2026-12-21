using System.Collections.Concurrent;
using AlUmmahNow.Data.Models.FileScanning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace AlUmmahNow.VisualImporterUno.Tests;

/// <summary>A loopback test service that also runs as a child so the manager can detect a real process exit.</summary>
public sealed class ScannerTestHost
{
    public static async Task Main()
    {
        var url = Environment.GetEnvironmentVariable("Kestrel__Endpoints__Http__Url");
        if (url == null) return;
        var state = new ScannerTestState();
        await using var app = Build(state, url);
        _ = Task.Run(async () =>
        {
            Console.ReadLine();
            if (Volatile.Read(ref state.IgnoreShutdown))
                await Task.Delay(Timeout.InfiniteTimeSpan);
            app.Lifetime.StopApplication();
        });
        await app.RunAsync();
    }

    internal static WebApplication Build(ScannerTestState state, string url = "http://127.0.0.1:0")
    {
        // CreateBuilder starts JSON file watchers before we can replace the configuration.
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls(url);
        builder.Services.AddSingleton(state);
        builder.Services.AddSignalR();
        var app = builder.Build();
        app.MapGet("/health", async (HttpContext http) =>
        {
            if (Volatile.Read(ref state.HangHealth))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, http.RequestAborted);
            }
            if (state.BeforeHealthAsync is { } beforeHealth)
            {
                if (!await beforeHealth(http.RequestAborted))
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
            Interlocked.Increment(ref state.HealthChecks);
            return Results.Ok(new { service = "FileScanService" });
        });
        app.MapPost("/test/wedge", () =>
        {
            Volatile.Write(ref state.HangHealth, true);
            Volatile.Write(ref state.IgnoreShutdown, true);
            foreach (var connection in state.Connections.Values)
            {
                connection.Abort();
            }
            return Results.Ok();
        });
        app.MapHub<ScannerTestHub>("/scanHub");
        return app;
    }
}

public sealed class ScannerTestState
{
    public int HealthChecks;
    public bool HangHealth;
    public bool IgnoreShutdown;
    public Func<CancellationToken, Task<bool>>? BeforeHealthAsync;
    public TimeSpan ConnectDelay;
    public readonly ConcurrentDictionary<string, HubCallerContext> Connections = new();
    public ScanSessionDto[] Sessions = [];
}

public sealed class ScannerTestHub(ScannerTestState state) : Microsoft.AspNetCore.SignalR.Hub
{
    public override async Task OnConnectedAsync()
    {
        if (state.ConnectDelay > TimeSpan.Zero)
            await Task.Delay(state.ConnectDelay, Context.ConnectionAborted);
        state.Connections[Context.ConnectionId] = Context;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        state.Connections.TryRemove(Context.ConnectionId, out _);
        return Task.CompletedTask;
    }

    public Task JoinApprovalsGroup() => Groups.AddToGroupAsync(Context.ConnectionId, "approvals");

    public ScanSessionDto[] GetAllSessions() => state.Sessions;
}
