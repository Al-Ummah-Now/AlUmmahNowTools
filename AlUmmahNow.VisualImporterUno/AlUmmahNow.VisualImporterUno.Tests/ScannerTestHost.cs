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
        await using var app = Build(new ScannerTestState(), url);
        _ = Task.Run(() =>
        {
            Console.ReadLine();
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
        app.MapGet("/health", () =>
        {
            Interlocked.Increment(ref state.HealthChecks);
            return Results.Ok(new { service = "FileScanService" });
        });
        app.MapHub<ScannerTestHub>("/scanHub");
        return app;
    }
}

public sealed class ScannerTestState
{
    public int HealthChecks;
    public readonly ConcurrentDictionary<string, HubCallerContext> Connections = new();
    public ScanSessionDto[] Sessions = [];
}

public sealed class ScannerTestHub(ScannerTestState state) : Microsoft.AspNetCore.SignalR.Hub
{
    public override Task OnConnectedAsync()
    {
        state.Connections[Context.ConnectionId] = Context;
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        state.Connections.TryRemove(Context.ConnectionId, out _);
        return Task.CompletedTask;
    }

    public Task JoinApprovalsGroup() => Groups.AddToGroupAsync(Context.ConnectionId, "approvals");

    public ScanSessionDto[] GetAllSessions() => state.Sessions;
}
