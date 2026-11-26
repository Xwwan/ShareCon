using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using ShareCon.Core;
using ShareCon.Platform.Mac;
using ShareCon.Platform.Windows;

namespace ShareCon.App;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
        {
            Console.Error.WriteLine("首版仅支持 Windows 11 与 macOS。");
            return 2;
        }
        var dataDir = ValueAfter(args, "--data-dir");
        var webPortText = ValueAfter(args, "--web-port");
        int webPort = webPortText is null ? 43821 : int.Parse(webPortText);
        if (webPort is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(webPort));
        var noBrowser = args.Contains("--no-browser", StringComparer.Ordinal);
        IInputPlatform platform = OperatingSystem.IsWindows()
            ? new WindowsInputAdapter() : new MacInputAdapter();
        await using var service = new ShareConService(platform, new SettingsStore(dataDir));
        service.Start();

        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string address = $"http://127.0.0.1:{webPort}";
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.UseUrls(address);
        builder.Logging.ClearProviders(); // Do not log requests carrying pairing codes or input data.
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (!string.Equals(context.Request.Host.Host, "127.0.0.1", StringComparison.Ordinal) ||
                context.Request.Host.Port != webPort)
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] =
                "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; object-src 'none'; frame-ancestors 'none'";
            if (context.Request.Method == "POST" &&
                !CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(context.Request.Headers["X-ShareCon-Token"].ToString()),
                    Encoding.ASCII.GetBytes(token)))
            {
                context.Response.StatusCode = 403;
                return;
            }
            await next();
        });

        app.MapGet("/", async context =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html");
            string html = await File.ReadAllTextAsync(path, Encoding.UTF8);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(html.Replace("__CSRF_TOKEN__", token, StringComparison.Ordinal));
        });
        app.MapGet("/api/status", () => Results.Json(service.Status()));
        app.MapGet("/api/discovery", () => Results.Json(service.DiscoveredDevices()));
        app.MapPost("/api/pair-code", () => Results.Json(service.GeneratePairCode()));
        app.MapPost("/api/pair", async (PairRequest request) =>
        {
            try { await service.PairAsync(request.Host, request.Code); return Results.Json(new { ok = true }); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapPost("/api/connect", async (DeviceRequest request) =>
        {
            try { await service.ConnectAsync(request.DeviceId); return Results.Json(new { ok = true }); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapPost("/api/disconnect", (DeviceRequest request) =>
        {
            service.Disconnect(request.DeviceId);
            return Results.Json(new { ok = true });
        });
        app.MapPost("/api/layout", (LayoutRequest request) =>
        {
            try { service.UpdateLayout(request.DeviceId, request.X, request.Y); return Results.Json(new { ok = true }); }
            catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        app.MapPost("/api/return-home", () =>
        {
            service.EmergencyReturn();
            return Results.Json(new { ok = true });
        });
        app.MapPost("/api/permissions", () =>
        {
            service.RequestPermissions();
            return Results.Json(service.Status());
        });
        app.MapPost("/api/shutdown", (HttpContext context) =>
        {
            // Finish the authenticated response before stopping Kestrel. The
            // enclosing await using then disposes the service and releases input.
            context.Response.OnCompleted(() =>
            {
                app.Lifetime.StopApplication();
                return Task.CompletedTask;
            });
            service.EmergencyReturn();
            return Results.Json(new { ok = true });
        });

        Console.WriteLine($"ShareCon 管理界面：{address}");
        Console.WriteLine($"输入通信端口：{service.ListenPort}/TCP");
        Console.WriteLine($"局域网发现端口：{LanDiscovery.DefaultPort}/UDP");
        if (!noBrowser)
        {
            try { Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }); }
            catch { /* The URL above remains available to open manually. */ }
        }
        await app.RunAsync();
        return 0;
    }

    private static string? ValueAfter(string[] args, string option)
    {
        int i = Array.IndexOf(args, option);
        return i < 0 ? null : i + 1 < args.Length ? args[i + 1]
            : throw new ArgumentException($"{option} 需要一个值");
    }

    private sealed record PairRequest(string Host, string Code);
    private sealed record DeviceRequest(string DeviceId);
    private sealed record LayoutRequest(string DeviceId, double X, double Y);
}
