using AlUmmahNow.Data.Database;
using AlUmmahNow.FileScanService.Services;
using AlUmmahNow.FileScanService.Hubs;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using AlUmmahNow.Data.Models.FileScanning;
using System.Linq;
using System.Net;

namespace AlUmmahNow.FileScanService
{
    public class Program
    {
        private static IServiceProvider? _serviceProvider;
        private static ILogger<Program>? _logger;
        private static SingletonManager? _singletonManager;

        public static async Task<int> Main(string[] args)
        {
            var logDirectory = Environment.GetEnvironmentVariable("TOOLS_SCANNER_LOG_DIR") ?? "logs";
            Log.Logger = new LoggerConfiguration()
                .WriteTo.Console()
                .WriteTo.File(Path.Combine(logDirectory, "filescan-service-.txt"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 30,
                    shared: true)
                .CreateLogger();

            try
            {
                Log.Information("Starting AlUmmahNow File Scan Service - Hybrid Mode");
                
                // Check for console-only commands first
                if (args.Length > 0 && await TryHandleConsoleCommand(args))
                {
                    return 0;
                }

                // Default: Run as SignalR Hub Host with back2ground workers
                return await RunAsSignalRServiceAsync(args);
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Service terminated unexpectedly");
                return 1;
            }
            finally
            {
                _singletonManager?.Dispose();
                Log.CloseAndFlush();
            }
        }

        private static async Task<bool> TryHandleConsoleCommand(string[] args)
        {
            // Only handle console commands that don't require the full web host
            var consoleCommands = new[] { "--help", "-h", "--list-sessions", "--status", "--singleton-info" };
            
            if (args.Length == 0 || !consoleCommands.Any(cmd => args.Contains(cmd)))
            {
                return false; // Not a console-only command
            }

            // Setup minimal services for console commands
            SetupMinimalServices();
            
            if (_serviceProvider == null || _logger == null)
            {
                Console.WriteLine("Service provider not initialized");
                return true;
            }

            try
            {
                // Parse command line arguments manually
                for (int i = 0; i < args.Length; i++)
                {
                    switch (args[i].ToLowerInvariant())
                    {
                        case "--help":
                        case "-h":
                            ShowHelp();
                            return true;

                        case "--list-sessions":
                            await HandleListSessionsAsync();
                            return true;

                        case "--status":
                            if (i + 1 < args.Length && Guid.TryParse(args[i + 1], out var sessionId))
                            {
                                await HandleStatusRequestAsync(sessionId);
                                return true;
                            }
                            Console.WriteLine("Error: --status requires a valid session ID");
                            return true;

                        case "--singleton-info":
                            HandleSingletonInfoRequest();
                            return true;
                    }
                }

                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error: {ex.Message}");
                return true;
            }
        }

        private static async Task<int> RunAsSignalRServiceAsync(string[] args)
        {
            var (builder, port) = CreateSignalRBuilder(args);

            // Initialize and check singleton status
            var loggerFactory = LoggerFactory.Create(b => b.AddSerilog());
            var singletonLogger = loggerFactory.CreateLogger<SingletonManager>();

            _singletonManager = new SingletonManager(singletonLogger, port);

            Log.Information("Checking singleton status for FileScanService on port {Port}", port);

            if (_singletonManager.IsAnotherInstanceRunning())
            {
                Log.Warning("Another instance of FileScanService is already running on port {Port}", port);
                Console.WriteLine("⚠️  Another instance of FileScanService is already running!");
                Console.WriteLine($"   Port: {port}");
                Console.WriteLine();
                Console.WriteLine("To stop the running instance, terminate its process or use the UI's service manager.");

                return 2; // Exit code 2 indicates another instance is running
            }

            Log.Information("No other instance detected - starting FileScanService as SignalR Hub Host");
            Console.WriteLine("✓ Starting FileScanService...");

            // Configure Serilog
            builder.Host.UseSerilog();

            // Register singleton manager in DI container
            builder.Services.AddSingleton(_singletonManager);

            var app = BuildSignalRApp(builder, port, () => _singletonManager?.GetLockInfo());

            // Bring the shared database up to the current schema (creates it if missing; adds indexes
            // introduced since it was created). The workers rely on these constraints.
            try
            {
                using var schemaScope = app.Services.CreateScope();
                await ImportDbSchema.EnsureUpToDateAsync(schemaScope.ServiceProvider.GetRequiredService<ImportDbContext>());
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Database schema upgrade failed");
                // Tools reads this line from the scanner's error output for its error report: kinds, no paths.
                Console.Error.WriteLine(DatabaseFailureLine(ex));
                return DatabaseFailedExitCode;
            }

            if (Environment.GetEnvironmentVariable("TOOLS_SCANNER_MANAGED") == "1" && Console.IsInputRedirected)
                _ = Task.Run(() => ListenForShutdownAsync(app.Lifetime));

            Log.Information("FileScanService SignalR Hub available at /scanHub on port {Port}", port);
            Console.WriteLine($"?? FileScanService running on port {port}");
            Console.WriteLine($"   SignalR Hub: http://localhost:{port}/scanHub");
            Console.WriteLine($"   Health Check: http://localhost:{port}/health");
            Console.WriteLine($"   Singleton Info: http://localhost:{port}/singleton");

            try
            {
                await app.RunAsync();
                return 0;
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Failed to start SignalR service");
                return 1;
            }
        }

        /// <summary>The database could not be opened or brought up to date.</summary>
        internal const int DatabaseFailedExitCode = 4;

        /// <summary>
        /// One line naming the failure: the exception types down the inner chain, and SQL error numbers. Never
        /// messages, which can hold paths and server names.
        /// </summary>
        internal static string DatabaseFailureLine(Exception error)
        {
            var parts = new List<string>();
            for (var e = error; e != null && parts.Count < 4; e = e.InnerException)
            {
                parts.Add(e switch
                {
                    Microsoft.Data.Sqlite.SqliteException sqlite => $"{e.GetType().Name} {sqlite.SqliteErrorCode}/{sqlite.SqliteExtendedErrorCode}",
                    Microsoft.Data.SqlClient.SqlException sql => $"{e.GetType().Name} {sql.Number}",
                    _ => e.GetType().Name,
                });
            }
            return "scanner-failure: database " + string.Join(" <- ", parts);
        }

        private static async Task ListenForShutdownAsync(IHostApplicationLifetime lifetime)
        {
            try
            {
                // The owner closes stdin on quit. EOF also covers a parent process that exited unexpectedly.
                var command = await Console.In.ReadLineAsync();
                if (command is null or "exit") lifetime.StopApplication();
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not read the scanner shutdown command");
            }
        }

        internal static (WebApplicationBuilder Builder, int Port) CreateSignalRBuilder(
            string[] args,
            Action<IConfigurationBuilder>? configureAdditionalConfig = null,
            bool registerBackgroundWorkers = true)
        {
            // Read settings at startup. On macOS, starting a watcher can block in the filesystem-wide sync call.
            var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false", .. args]);
            configureAdditionalConfig?.Invoke(builder.Configuration);

            // Resolve a loopback-only port before clearing Kestrel endpoint configuration so that
            // any wildcard or non-loopback Kestrel:Endpoints:* / ASPNETCORE_URLS values cannot be
            // bound alongside our explicit loopback listener.
            var port = ResolvePort(builder.Configuration);
            ClearConfiguredKestrelEndpoints(builder.Configuration);
            builder.WebHost.UseKestrel(options => ConfigureLoopbackEndpoint(options, port));

            // Bulk approval requests can carry thousands of IDs. Keep a finite limit on the local hub.
            builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = 1024 * 1024);

            // The local database file, or a SQL Server set up on purpose (ImportDbConnection)
            var configuration = builder.Configuration;
            builder.Services.AddDbContext<ImportDbContext>(options => ImportDbConnection.Configure(options,
                configuration.GetConnectionString("DefaultConnection"), configuration[ImportDbConnection.DataDirectoryKey]));

            // Register services
            builder.Services.AddScoped<IFileScanEngine, FileScanEngine>();
            builder.Services.AddScoped<IHashCalculator, HashCalculator>();
            builder.Services.AddScoped<IMetadataExtractor, MetadataExtractor>();
            // One watcher registry per process: a singleton hosted service that restores active watches at
            // startup and outlives hub calls (it opens a DI scope per operation and per file event).
            builder.Services.AddSingleton<FileWatchService>();
            builder.Services.AddSingleton<IFileWatchService>(sp => sp.GetRequiredService<FileWatchService>());
            builder.Services.AddScoped<IApprovalService, ApprovalService>();

            if (registerBackgroundWorkers)
            {
                // Restore watches after yielding so slow/offline network shares cannot block Kestrel from binding /health.
                builder.Services.AddHostedService<FileWatchHostedService>();
                builder.Services.AddHostedService<FileScanWorker>();
                builder.Services.AddHostedService<ImportWorker>();
            }

            // Configure CORS for SignalR clients
            builder.Services.AddCors(ConfigureSignalRCors);

            return (builder, port);
        }

        internal static WebApplication BuildSignalRApp(
            WebApplicationBuilder builder,
            int port,
            Func<object?>? getLockInfo = null)
        {
            var app = builder.Build();

            // Block DNS rebinding (non-loopback Host headers) and cross-origin WebSocket upgrades
            // from same-machine web pages before CORS or SignalR routing runs.
            app.Use(ValidateLoopbackHostAndOriginAsync);

            // Enable CORS
            app.UseCors();

            MapFileScanEndpoints(app, port, getLockInfo);

            // Defense in depth: verify Kestrel bound exclusively to loopback once started.
            app.Lifetime.ApplicationStarted.Register(() =>
            {
                if (!AreAllBoundAddressesLoopback(app.Services, out var nonLoopback))
                {
                    Log.Fatal("Refusing to serve FileScanService on non-loopback address(es): {Addresses}", string.Join(", ", nonLoopback));
                    app.Lifetime.StopApplication();
                }
            });

            return app;
        }

        internal static async Task ValidateLoopbackHostAndOriginAsync(HttpContext context, RequestDelegate next)
        {
            var host = context.Request.Host.Host;
            if (string.IsNullOrEmpty(host) || !IsLoopbackHost(host))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync("Forbidden: non-loopback Host header.");
                return;
            }

            if (context.Request.Headers.TryGetValue("Origin", out var origins))
            {
                foreach (var rawOrigin in origins)
                {
                    if (string.IsNullOrWhiteSpace(rawOrigin))
                    {
                        continue;
                    }

                    if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var originUri)
                        || (!string.Equals(originUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(originUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                        || !IsLoopbackHost(originUri.Host))
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await context.Response.WriteAsync("Forbidden: non-loopback Origin header.");
                        return;
                    }
                }
            }

            await next(context);
        }

        internal static void ClearConfiguredKestrelEndpoints(ConfigurationManager configuration)
        {
            // Wipe every Kestrel:Endpoints:* key and ASPNETCORE_URLS/urls from configuration so
            // Kestrel's default configuration loader never binds a configured wildcard endpoint
            // alongside ConfigureLoopbackEndpoint.
            var overrides = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["urls"] = null,
                ["ASPNETCORE_URLS"] = null,
                ["Kestrel:Endpoints"] = null,
            };

            foreach (var kvp in configuration.AsEnumerable())
            {
                if (kvp.Key.StartsWith("Kestrel:Endpoints", StringComparison.OrdinalIgnoreCase))
                {
                    overrides[kvp.Key] = null;
                }
            }

            configuration.AddInMemoryCollection(overrides);
        }

        internal static bool AreAllBoundAddressesLoopback(IServiceProvider services, out List<string> nonLoopbackAddresses)
        {
            nonLoopbackAddresses = new List<string>();
            var addresses = services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
            if (addresses is null || addresses.Count == 0)
            {
                return false;
            }

            foreach (var address in addresses)
            {
                if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || !IsLoopbackHost(uri.Host))
                {
                    nonLoopbackAddresses.Add(address);
                }
            }

            return nonLoopbackAddresses.Count == 0;
        }

        internal static void ConfigureLoopbackEndpoint(KestrelServerOptions options, int port)
        {
            // Replace Kestrel's default configuration loader with an empty configuration so no
            // Kestrel:Endpoints:* entry can bind a non-loopback interface, then bind loopback only.
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.ListenLocalhost(port);
        }

        internal static void ConfigureSignalRCors(CorsOptions options)
        {
            options.AddDefaultPolicy(policy =>
            {
                policy.SetIsOriginAllowed(origin =>
                      {
                          if (string.IsNullOrEmpty(origin) || !Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                          {
                              return false;
                          }

                          return IsLoopbackHost(uri.Host);
                      })
                      .AllowAnyHeader()
                      .AllowAnyMethod()
                      .AllowCredentials();
            });
        }

        internal static void MapFileScanEndpoints(IEndpointRouteBuilder endpoints, int port, Func<object?>? getLockInfo = null)
        {
            endpoints.MapHub<FileScanHub>("/scanHub");

            endpoints.MapGet("/health", () => Results.Ok(new
            {
                status = "healthy",
                service = "FileScanService",
                signalRHub = "/scanHub",
                timestamp = DateTime.UtcNow,
                processId = Environment.ProcessId,
                port = port
            }));

            endpoints.MapGet("/singleton", () => Results.Ok(new
            {
                singleton = true,
                lockInfo = getLockInfo?.Invoke(),
                service = "FileScanService",
                timestamp = DateTime.UtcNow
            }));

            endpoints.MapGet("/", () => Results.Ok(new
            {
                message = "AlUmmahNow File Scan Service - SignalR Hub Host",
                signalRHub = "/scanHub",
                health = "/health",
                singleton = "/singleton",
                consoleCommands = new
                {
                    help = "Add --help argument when starting",
                    listSessions = "Add --list-sessions argument when starting",
                    status = "Add --status <session-id> argument when starting",
                    singletonInfo = "Add --singleton-info argument for singleton status"
                }
            }));
        }

        internal static int ResolvePort(IConfiguration configuration)
        {
            // Match Kestrel's own precedence (endpoint config before ASPNETCORE_URLS), then fall
            // back to the client-style FileScanService:Url and finally 5000. Only loopback URLs
            // are accepted so the unauthenticated hub is never exposed on non-loopback interfaces.
            if (TryParseLoopbackPort(configuration["Kestrel:Endpoints:Http:Url"], "Kestrel:Endpoints:Http:Url", out var kestrelPort))
            {
                return kestrelPort;
            }

            if (TryParseLoopbackPortFromUrls(configuration["ASPNETCORE_URLS"], "ASPNETCORE_URLS", out var aspnetPort))
            {
                return aspnetPort;
            }

            if (TryParseLoopbackPort(configuration["FileScanService:Url"], "FileScanService:Url", out var servicePort))
            {
                return servicePort;
            }

            return 5000;
        }

        private static bool TryParseLoopbackPortFromUrls(string? urls, string key, out int port)
        {
            port = 0;
            if (string.IsNullOrWhiteSpace(urls))
            {
                return false;
            }

            var entries = urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            // Prefer an http:// entry when both https:// and http:// are present (e.g. dev launch profile)
            // because SignalR clients connect over HTTP on loopback.
            int? fallbackPort = null;
            foreach (var raw in entries)
            {
                if (!TryParseLoopbackUri(raw, key, out var uri))
                {
                    continue;
                }

                if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                {
                    port = uri.Port;
                    return true;
                }

                fallbackPort ??= uri.Port;
            }

            if (fallbackPort.HasValue)
            {
                port = fallbackPort.Value;
                return true;
            }

            return false;
        }

        private static bool TryParseLoopbackPort(string? value, string key, out int port)
        {
            port = 0;
            if (!TryParseLoopbackUri(value, key, out var uri))
            {
                return false;
            }

            port = uri.Port;
            return true;
        }

        private static bool TryParseLoopbackUri(string? value, string key, out Uri uri)
        {
            uri = null!;
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            var trimmed = value.Trim();
            if (trimmed.Contains("://*:", StringComparison.Ordinal) || trimmed.Contains("://+:", StringComparison.Ordinal))
            {
                Log.Warning("Ignoring wildcard URL '{Url}' in {Key}; FileScanService binds to loopback only.", trimmed, key);
                return false;
            }

            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
                || (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            if (!IsLoopbackHost(parsed.Host))
            {
                Log.Warning("Ignoring non-loopback URL '{Url}' in {Key}; FileScanService binds to loopback only.", trimmed, key);
                return false;
            }

            // Reject explicit :0 (dynamic port) so SingletonManager and Kestrel never disagree.
            var hasExplicitZeroPort = trimmed.EndsWith(":0", StringComparison.Ordinal) || trimmed.Contains(":0/", StringComparison.Ordinal);
            if (hasExplicitZeroPort || parsed.Port is <= 0 or > 65535)
            {
                return false;
            }

            uri = parsed;
            return true;
        }

        internal static bool IsLoopbackHost(string host)
        {
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
        }

        private static void ShowHelp()
        {
            Console.WriteLine("AlUmmahNow File Scan Service - SignalR Hub Host with Singleton Management");
            Console.WriteLine();
            Console.WriteLine("Default mode: Runs as SignalR Hub Host on http://localhost:5000");
            Console.WriteLine("SignalR Hub available at: /scanHub");
            Console.WriteLine();
            Console.WriteLine("?? Singleton Behavior:");
            Console.WriteLine("  - Only one instance can run per port");
            Console.WriteLine("  - Uses global mutex + file lock + port binding for enforcement");
            Console.WriteLine("  - Exit codes: 0=success, 1=error, 2=another instance running, 3=lock failed");
            Console.WriteLine();
            Console.WriteLine("Console commands (when used as arguments):");
            Console.WriteLine("  -h, --help                    Show this help information");
            Console.WriteLine("  --list-sessions               List all scan sessions");
            Console.WriteLine("  --status <SESSION_ID>         Get status of a specific scan session");
            Console.WriteLine("  --singleton-info              Show singleton lock information");
            Console.WriteLine();
            Console.WriteLine("HTTP Endpoints:");
            Console.WriteLine("  GET /                         Service information");
            Console.WriteLine("  GET /health                   Health check with singleton status");
            Console.WriteLine("  GET /singleton                Detailed singleton information");
            Console.WriteLine("  WS  /scanHub                  SignalR hub for real-time communication");
            Console.WriteLine();
            Console.WriteLine("Examples:");
            Console.WriteLine("  FileScanService.exe                                      # Run as SignalR service (default)");
            Console.WriteLine("  FileScanService.exe --help                               # Show this help");
            Console.WriteLine("  FileScanService.exe --singleton-info                    # Check singleton status");
            Console.WriteLine("  FileScanService.exe --list-sessions                     # List sessions");
            Console.WriteLine("  FileScanService.exe --status 12345678-1234-1234-...    # Check status");
            Console.WriteLine();
            Console.WriteLine("For file scanning operations, use SignalR clients:");
            Console.WriteLine("  - AlUmmahNow.DataImporter (SignalR client)");
            Console.WriteLine("  - AlUmmahNow.VisualImporter (SignalR client with service management)");
        }

        private static void HandleSingletonInfoRequest()
        {
            var port = 5000; // Default port
            var loggerFactory = LoggerFactory.Create(builder => builder.AddSerilog());
            var logger = loggerFactory.CreateLogger<SingletonManager>();

            using var singletonManager = new SingletonManager(logger, port);

            var lockInfo = singletonManager.GetLockInfo();
            var isRunning = singletonManager.IsAnotherInstanceRunning();

            Console.WriteLine("AlUmmahNow FileScanService - Singleton Status");
            Console.WriteLine(new string('=', 50));
            Console.WriteLine();
            Console.WriteLine($"Service Port: {lockInfo.Port}");
            Console.WriteLine($"Port In Use: {lockInfo.IsPortInUse}");
            Console.WriteLine($"Another Instance Running: {(isRunning ? "YES" : "NO")}");
            Console.WriteLine();

            if (isRunning)
            {
                Console.WriteLine("Port is currently in use by another service instance.");
                Console.WriteLine();
                Console.WriteLine("Current Process Info:");
                Console.WriteLine($"  Process ID: {lockInfo.CurrentProcessId}");
                Console.WriteLine($"  Process Name: {lockInfo.CurrentProcessName}");
                Console.WriteLine($"  Machine: {lockInfo.MachineName}");
                Console.WriteLine();
                Console.WriteLine("To stop the running instance:");
                Console.WriteLine("  - Use the VisualImporter's service management UI");
                Console.WriteLine("  - Use task manager to find and end the FileScanService process");
            }
            else
            {
                Console.WriteLine("No running instance detected.");
                Console.WriteLine("Service can be started normally.");
            }
        }

        private static async Task HandleListSessionsAsync()
        {
            using var scope = _serviceProvider!.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ImportDbContext>();

            var sessions = await dbContext.ScanSessions
                .OrderByDescending(s => s.CreatedAt)
                .Take(20)
                .ToListAsync();

            if (!sessions.Any())
            {
                Console.WriteLine("No scan sessions found.");
                return;
            }

            Console.WriteLine($"{"Session ID",-36} {"Status",-12} {"Path",-40} {"Created",-20} {"Files Found",-12}");
            Console.WriteLine(new string('-', 120));

            foreach (var session in sessions)
            {
                Console.WriteLine($"{session.Id,-36} {session.Status,-12} {session.RootPath,-40} {session.CreatedAt:yyyy-MM-dd HH:mm}  {session.FilesFound,-12}");
            }
        }

        private static async Task HandleStatusRequestAsync(Guid sessionId)
        {
            using var scope = _serviceProvider!.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<ImportDbContext>();

            var session = await dbContext.ScanSessions.FindAsync(sessionId);
            if (session == null)
            {
                Console.WriteLine($"Session {sessionId} not found.");
                return;
            }

            Console.WriteLine($"Session ID: {session.Id}");
            Console.WriteLine($"Status: {session.Status}");
            Console.WriteLine($"Path: {session.RootPath}");
            Console.WriteLine($"Created: {session.CreatedAt:yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine($"Started: {session.StartedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "Not started"}");
            Console.WriteLine($"Completed: {session.CompletedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "Not completed"}");
            Console.WriteLine($"Progress: {session.ProgressPercentage:F1}%");
            Console.WriteLine($"Files Found: {session.FilesFound}");
            Console.WriteLine($"Directories Processed: {session.DirectoriesProcessed}/{session.TotalDirectories}");
            Console.WriteLine($"Current Operation: {session.CurrentOperation ?? "None"}");
            
            if (!string.IsNullOrEmpty(session.ErrorMessage))
            {
                Console.WriteLine($"Error: {session.ErrorMessage}");
            }
        }

        private static void SetupMinimalServices()
        {
            var configuration = new ConfigurationBuilder()
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.json", optional: true)
                .AddUserSecrets<Program>()
                .Build();

            var services = new ServiceCollection();

            // Add configuration
            services.AddSingleton<IConfiguration>(configuration);

            // Add logging
            services.AddLogging(builder =>
            {
                builder.ClearProviders();
                builder.AddSerilog();
            });

            services.AddDbContext<ImportDbContext>(options => ImportDbConnection.Configure(options,
                configuration.GetConnectionString("DefaultConnection"), configuration[ImportDbConnection.DataDirectoryKey]));

            _serviceProvider = services.BuildServiceProvider();
            _logger = _serviceProvider.GetRequiredService<ILogger<Program>>();
        }
    }

    /// <summary>
    /// Simple console logger provider for singleton manager
    /// </summary>
    public class ConsoleLoggerProvider : ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
        {
            return new ConsoleLogger(categoryName);
        }

        public void Dispose() { }
    }

    /// <summary>
    /// Simple console logger implementation
    /// </summary>
    public class ConsoleLogger : Microsoft.Extensions.Logging.ILogger
    {
        private readonly string _categoryName;

        public ConsoleLogger(string categoryName)
        {
            _categoryName = categoryName;
        }

        public IDisposable BeginScope<TState>(TState state) => null!;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var message = formatter(state, exception);
            var timestamp = DateTime.Now.ToString("HH:mm:ss");
            Console.WriteLine($"[{timestamp}] [{logLevel}] {_categoryName}: {message}");
            
            if (exception != null)
            {
                Console.WriteLine($"[{timestamp}] [ERROR] Exception: {exception}");
            }
        }
    }
}
