using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using System.Windows.Forms;

const int Port = 43828;
const int UnityPort = 43829;
const string PairingCode = "LAZY-H20";
string certPath = Path.Combine(AppContext.BaseDirectory, "h20-bridge.pfx");
string certPassword = "h20-local-bridge";
using var certificate = LoadOrCreateCertificate(certPath, certPassword);
string fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
var addresses = NetworkInterface.GetAllNetworkInterfaces()
    .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType != NetworkInterfaceType.Loopback)
    .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
    .Where(entry => entry.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(entry.Address))
    .Select(entry => entry.Address)
    .Distinct()
    .ToArray();

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Any, Port, listen =>
    listen.UseHttps(certificate)));
var app = builder.Build();
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });
using var udp = new UdpClient();
var slots = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
DashboardForm? dashboard = null;

app.MapGet("/", () => Results.Text("H20 phone bridge is running."));
app.Map("/h20", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    string? slot = null;
    long lastPingSent = 0;
    double offsetMs = 0;
    float uncertainty = float.PositiveInfinity;
    var receiveBuffer = new byte[4096];
    try
    {
        while (socket.State == WebSocketState.Open && !context.RequestAborted.IsCancellationRequested)
        {
            lastPingSent = Stopwatch.GetTimestamp();
            await Send(socket, new { type = "clockPing", hostSendMs = ToMs(lastPingSent) }, context.RequestAborted);
            var received = await Receive(socket, receiveBuffer, context.RequestAborted);
            if (received == null) break;
            using var doc = JsonDocument.Parse(received);
            var root = doc.RootElement;
            string type = root.GetProperty("type").GetString() ?? "";
            if (type == "hello")
            {
                string code = root.GetProperty("code").GetString() ?? "";
                string requestedSlot = root.GetProperty("slot").GetString() ?? "";
                if (code != PairingCode || requestedSlot is not ("A" or "B") || !slots.TryAdd(requestedSlot, 0))
                {
                    await Send(socket, new { type = "rejected", reason = "配對碼錯誤或此參與者已連線" }, context.RequestAborted);
                    return;
                }
                slot = requestedSlot;
                dashboard?.SetPhoneStatus(slot, true, "手機已連線；等待 RR 資料");
                await Emit(udp, new { type = "bridge", slot, connected = true, status = "手機已連線" });
                continue;
            }
            if (slot == null) continue;
            if (type == "clockPong")
            {
                long recvTicks = Stopwatch.GetTimestamp();
                double phoneMs = root.GetProperty("phoneElapsedMs").GetDouble();
                double sendMs = root.GetProperty("hostSendMs").GetDouble();
                double recvMs = ToMs(recvTicks);
                uncertainty = (float)Math.Max(0, (recvMs - sendMs) / 2d);
                offsetMs = (sendMs + recvMs) / 2d - phoneMs;
                await Emit(udp, new { type = "clock", slot, uncertaintyMs = uncertainty, synchronized = uncertainty <= 500f });
                continue;
            }
            if (type == "rr")
            {
                double phoneMs = root.GetProperty("phoneElapsedMs").GetDouble();
                double rr = root.GetProperty("rrMs").GetDouble();
                bool quality = root.TryGetProperty("qualityGood", out var q) && q.GetBoolean();
                await Emit(udp, new { type = "rr", slot, hostTimestampMs = phoneMs + offsetMs,
                    rrMs = rr, qualityGood = quality && uncertainty <= 500f });
            }
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception ex) { Console.WriteLine($"Bridge connection ended: {ex.Message}"); }
    finally
    {
        if (slot != null)
        {
            slots.TryRemove(slot, out _);
            dashboard?.SetPhoneStatus(slot, false, "手機未連線");
            await Emit(udp, new { type = "bridge", slot, connected = false, status = "手機已中斷" });
        }
    }
});

dashboard = new DashboardForm(fingerprint, addresses);
dashboard.FormClosed += (_, _) => app.Lifetime.StopApplication();
var uiThread = new Thread(() => Application.Run(dashboard)) { IsBackground = false, Name = "H20 status window" };
uiThread.SetApartmentState(ApartmentState.STA);
uiThread.Start();
try
{
    await app.StartAsync();
    dashboard.SetServiceStatus("PC WSS 接收服務：執行中");
    await app.WaitForShutdownAsync();
}
catch (Exception exception)
{
    dashboard.SetServiceStatus($"服務啟動失敗：{exception.Message}");
    await Task.Delay(Timeout.Infinite, app.Lifetime.ApplicationStopping);
}
finally
{
    await app.StopAsync();
}

static double ToMs(long ticks) => ticks * 1000d / Stopwatch.Frequency;
static async Task Emit(UdpClient udp, object message)
{
    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
    await udp.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, UnityPort));
}
static async Task Send(WebSocket socket, object message, CancellationToken ct)
{
    byte[] bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message));
    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
}
static async Task<string?> Receive(WebSocket socket, byte[] buffer, CancellationToken ct)
{
    using var ms = new MemoryStream();
    WebSocketReceiveResult result;
    do
    {
        result = await socket.ReceiveAsync(buffer, ct);
        if (result.MessageType == WebSocketMessageType.Close) return null;
        ms.Write(buffer, 0, result.Count);
        if (ms.Length > 8192) throw new InvalidDataException("Message too large");
    } while (!result.EndOfMessage);
    return Encoding.UTF8.GetString(ms.ToArray());
}
static X509Certificate2 LoadOrCreateCertificate(string path, string password)
{
    if (File.Exists(path)) return new X509Certificate2(path, password, X509KeyStorageFlags.Exportable);
    using RSA rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=LazyAlchemist-H20-Local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName("localhost");
    san.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(san.Build());
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
    using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
    File.WriteAllBytes(path, generated.Export(X509ContentType.Pfx, password));
    return new X509Certificate2(path, password, X509KeyStorageFlags.Exportable);
}
