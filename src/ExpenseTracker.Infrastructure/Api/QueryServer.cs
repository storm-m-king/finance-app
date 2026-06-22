using System.Net;
using System.Security.Cryptography;
using ExpenseTracker.Services.Contracts;

namespace ExpenseTracker.Infrastructure.Api;

/// <summary>
/// Lightweight HTTP listener bound to localhost that serves database queries
/// and safe write commands for the embedded copilot terminal.
/// </summary>
public sealed class QueryServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly QueryRequestHandler _handler;
    private readonly IAppLogger _logger;
    private CancellationTokenSource? _cts;
    private Task? _listenTask;

    /// <summary>
    /// Bearer token required on every request. Injected into the PTY environment
    /// so only the copilot terminal can authenticate.
    /// </summary>
    public string BearerToken { get; }

    /// <summary>
    /// The port the server is listening on.
    /// </summary>
    public int Port { get; }

    public QueryServer(ISqliteConnectionFactory connectionFactory, IAppLogger logger)
    {
        _handler = new QueryRequestHandler(connectionFactory, logger);
        _logger = logger;
        BearerToken = GenerateToken();
        Port = GetAvailablePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
    }

    public void Start()
    {
        _listener.Start();
        _cts = new CancellationTokenSource();
        _listenTask = ListenLoopAsync(_cts.Token);
        _logger.Info($"QueryServer listening on http://127.0.0.1:{Port}");
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _listener.Close();
        try { _listenTask?.Wait(TimeSpan.FromSeconds(2)); } catch { /* shutting down */ }
        _cts?.Dispose();
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) { break; }

            // Fire-and-forget per request — acceptable for a local single-user tool.
            _ = HandleRequestAsync(ctx);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            if (!Authenticate(ctx))
            {
                _logger.Info("QueryServer: rejected unauthenticated request");
                await WriteResponse(ctx, 401, """{"error":"Unauthorized"}""");
                return;
            }

            var path = ctx.Request.Url?.AbsolutePath ?? "";
            var method = ctx.Request.HttpMethod;

            switch (path)
            {
                case "/query" when method == "GET":
                    await _handler.HandleQueryAsync(ctx);
                    break;
                case "/command" when method == "POST":
                    await _handler.HandleCommandAsync(ctx);
                    break;
                case "/health" when method == "GET":
                    await WriteResponse(ctx, 200, """{"status":"ok"}""");
                    break;
                default:
                    await WriteResponse(ctx, 404, """{"error":"Not found"}""");
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.Error("QueryServer: unhandled error processing request", ex);
            try { await WriteResponse(ctx, 500, """{"error":"Internal server error"}"""); } catch { }
        }
    }

    private bool Authenticate(HttpListenerContext ctx)
    {
        // /health is unauthenticated so the copilot can verify the server is up.
        if (ctx.Request.Url?.AbsolutePath == "/health")
            return true;

        var auth = ctx.Request.Headers["Authorization"];
        return auth != null && auth == $"Bearer {BearerToken}";
    }

    private static async Task WriteResponse(HttpListenerContext ctx, int statusCode, string json)
    {
        ctx.Response.StatusCode = statusCode;
        ctx.Response.ContentType = "application/json";
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private static string GenerateToken()
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
    }

    private static int GetAvailablePort()
    {
        // Bind to port 0 to let the OS assign an available port, then release it.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
