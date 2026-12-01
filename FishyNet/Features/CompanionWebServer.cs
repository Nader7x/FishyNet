using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FishyNet.Features;

public sealed record CompanionStatusPayload(
    string Version,
    bool IsRedirecting,
    bool IsGamingBoostActive,
    string TotalDownload,
    string TotalUpload,
    int OnlineDevices,
    int ThrottledDevices,
    int BlockedDevices);

[JsonSerializable(typeof(CompanionStatusPayload))]
internal partial class CompanionWebJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Opt-in, PIN-protected minimal local HTTP Companion HUD using built-in HttpListener (zero NuGet deps).
/// Disabled by default; lets users check live speeds and toggle Gaming Boost or Redirection from a phone.
/// </summary>
public sealed class CompanionWebServer : IDisposable
{
    private readonly Func<CompanionStatusPayload> _getStatus;
    private readonly Action _toggleGamingBoost;
    private readonly Action _toggleRedirection;

    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public bool IsRunning => _listener is { IsListening: true };
    public string AccessPin { get; private set; } = string.Empty;
    public int Port { get; private set; }
    public string ListenUrl => Port > 0 ? $"http://localhost:{Port}/" : string.Empty;

    public CompanionWebServer(
        Func<CompanionStatusPayload> getStatus,
        Action toggleGamingBoost,
        Action toggleRedirection)
    {
        _getStatus = getStatus;
        _toggleGamingBoost = toggleGamingBoost;
        _toggleRedirection = toggleRedirection;
    }

    public bool Start(int port, out string? error)
    {
        error = null;
        if (IsRunning) return true;

        AccessPin = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
        Port = port;

        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://+:{port}/");
            _listener.Start();
        }
        catch
        {
            try
            {
                _listener?.Close();
                _listener = new HttpListener();
                _listener.Prefixes.Add($"http://localhost:{port}/");
                _listener.Start();
            }
            catch (Exception ex)
            {
                error = ex.Message;
                _listener = null;
                return false;
            }
        }

        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(ct), ct);
        return true;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); _listener?.Close(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    public bool IsPinAuthorized(string? providedPin) =>
        !string.IsNullOrEmpty(AccessPin) &&
        !string.IsNullOrEmpty(providedPin) &&
        CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(AccessPin),
            Encoding.UTF8.GetBytes(providedPin.Trim()));

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleRequestAsync(ctx), ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/")
            {
                byte[] html = Encoding.UTF8.GetBytes(DashboardHtml);
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = html.Length;
                await ctx.Response.OutputStream.WriteAsync(html).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            string? pin = ctx.Request.Headers["X-FishyNet-Pin"] ?? ctx.Request.QueryString["pin"];
            if (!IsPinAuthorized(pin))
            {
                ctx.Response.StatusCode = 401;
                byte[] body = "{\"error\":\"Invalid PIN\"}"u8.ToArray();
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            if (path == "/api/gaming-boost" && ctx.Request.HttpMethod == "POST")
            {
                _toggleGamingBoost();
            }
            else if (path == "/api/toggle-redirection" && ctx.Request.HttpMethod == "POST")
            {
                _toggleRedirection();
            }

            CompanionStatusPayload payload = _getStatus();
            byte[] json = JsonSerializer.SerializeToUtf8Bytes(payload, CompanionWebJsonContext.Default.CompanionStatusPayload);
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = json.Length;
            await ctx.Response.OutputStream.WriteAsync(json).ConfigureAwait(false);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Close(); } catch { }
        }
    }

    public void Dispose() => Stop();

    private const string DashboardHtml = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>FishyNet Companion HUD</title>
<style>
body{margin:0;font-family:system-ui,sans-serif;background:#07090d;color:#f8fafc;display:flex;justify-content:center;padding:20px}
.card{width:100%;max-width:420px;background:rgba(19,25,38,.7);border:1px solid rgba(255,255,255,.15);border-radius:16px;padding:18px;backdrop-filter:blur(12px)}
h1{margin:0 0 12px;font-size:18px;color:#22d3ee}
.grid{display:grid;grid-template-columns:1fr 1fr;gap:10px;margin:14px 0}
.stat{background:rgba(8,10,15,.55);border:1px solid rgba(255,255,255,.1);border-radius:12px;padding:10px}
.lbl{font-size:11px;color:#8493a8}.val{font-size:18px;font-weight:700;margin-top:4px}
button{width:100%;padding:10px;border-radius:10px;border:1px solid #22d3ee;background:rgba(34,211,238,.18);color:#f8fafc;font-weight:600;margin-top:8px;cursor:pointer}
input{width:100%;box-sizing:border-box;padding:8px 10px;border-radius:8px;border:1px solid rgba(255,255,255,.2);background:#0d1017;color:#fff}
</style>
</head>
<body>
<div class="card">
<h1>FishyNet Companion</h1>
<input id="pin" placeholder="Enter 6-digit PIN" maxlength="6" oninput="poll()">
<div class="grid">
  <div class="stat"><div class="lbl">Download</div><div class="val" id="dl">--</div></div>
  <div class="stat"><div class="lbl">Upload</div><div class="val" id="ul">--</div></div>
  <div class="stat"><div class="lbl">Hosts Online</div><div class="val" id="hosts">--</div></div>
  <div class="stat"><div class="lbl">Status</div><div class="val" id="mode">--</div></div>
</div>
<button onclick="act('/api/gaming-boost')">Toggle Gaming Boost</button>
<button onclick="act('/api/toggle-redirection')">Toggle Redirection</button>
</div>
<script>
async function poll(){
  const pin=document.getElementById('pin').value.trim(); if(pin.length<6) return;
  const r=await fetch('/api/status',{headers:{'X-FishyNet-Pin':pin}}); if(!r.ok) return;
  const d=await r.json();
  document.getElementById('dl').textContent=d.totalDownload;
  document.getElementById('ul').textContent=d.totalUpload;
  document.getElementById('hosts').textContent=d.onlineDevices;
  document.getElementById('mode').textContent=d.isGamingBoostActive?'GAMING':(d.isRedirecting?'ACTIVE':'MONITOR');
}
async function act(p){
  const pin=document.getElementById('pin').value.trim();
  await fetch(p,{method:'POST',headers:{'X-FishyNet-Pin':pin}}); poll();
}
setInterval(poll,2000);
</script>
</body></html>
""";
}
