using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Zeroconf;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.IO.Pipes;
using System.IO;
using WindowsFormsApp1;
using System.Collections.Generic;
using System.Threading;

public class RFIDController
{
    private readonly HttpClient _httpClient;
    private const string PIPE_NAME = "RFIDController";
    private CF600Controller? _mockReader;

    private readonly Dictionary<string, string> _readerPipes = new();
    private readonly object _lock = new();

    public bool IsRunning { get; set; } = true;

    private RSA? _rsaKeyPair;
    private string? _publicKeyPem;
    private string? _accessToken;
    private string? _serverBaseUrl;

    public RFIDController()
    {
        _httpClient = new HttpClient();
    }

    public async Task<bool> TimServerQuaZeroconf(string serviceType = "_nsp._tcp.local.")
    {
        try
        {
            Console.WriteLine($"[Zeroconf] Đang tìm kiếm dịch vụ {serviceType} ...");
            var responses = await ZeroconfResolver.ResolveAsync(serviceType);
            if (responses == null || responses.Count == 0)
            {
                Console.WriteLine("[Zeroconf] Không tìm thấy dịch vụ nào.");
                return false;
            }

            foreach (var host in responses)
            {
                if (host.Services != null && host.Services.Count > 0)
                {
                    var service = host.Services.First().Value;
                    var ip = host.IPAddress;
                    var port = service.Port;

                    _serverBaseUrl = $"http://{ip}:{port}";
                    _httpClient.BaseAddress = new Uri(_serverBaseUrl);

                    Console.WriteLine($"[Zeroconf] Đã phát hiện Server tại: {_serverBaseUrl}");
                    return true;
                }
            }
            Console.WriteLine("[Zeroconf] Không có host hợp lệ nào.");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Zeroconf LỖI] {ex.Message}");
            return false;
        }
    }

    private void TaoCapKhoaRsa()
    {
        if (_rsaKeyPair != null) return;

        _rsaKeyPair = RSA.Create(2048);
        _publicKeyPem = XuatPublicKeyPem(_rsaKeyPair);
    }

    private static string XuatPublicKeyPem(RSA rsa)
    {
        var publicKeyBytes = rsa.ExportSubjectPublicKeyInfo();
        var base64 = Convert.ToBase64String(publicKeyBytes);
        var sb = new StringBuilder();
        sb.AppendLine("-----BEGIN PUBLIC KEY-----");
        for (int i = 0; i < base64.Length; i += 64)
        {
            sb.AppendLine(base64.Substring(i, Math.Min(64, base64.Length - i)));
        }
        sb.AppendLine("-----END PUBLIC KEY-----");
        return sb.ToString();
    }

    public async Task<bool> ThucHienHandshakeAsync(int devicePort = 0)
    {
        if (string.IsNullOrEmpty(_serverBaseUrl))
        {
            Console.WriteLine("[Handshake] Chưa có URL của Server, không thể kết nối.");
            return false;
        }

        TaoCapKhoaRsa();
        if (string.IsNullOrEmpty(_publicKeyPem))
        {
            Console.WriteLine("[Handshake] Lỗi sinh Public Key PEM.");
            return false;
        }

        try
        {
            var payload = new
            {
                public_key = _publicKeyPem,
                device_host = LayDiaChiIP(),
                device_port = devicePort
            };

            var json = JsonSerializer.Serialize(payload);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var resp = await _httpClient.PostAsync("/server/accept/", content);
            if (!resp.IsSuccessStatusCode)
            {
                Console.WriteLine($"[Handshake] Server trả về lỗi {(int)resp.StatusCode}: {resp.ReasonPhrase}");
                var body = await resp.Content.ReadAsStringAsync();
                Console.WriteLine($"[Handshake] Nội dung phản hồi: {body}");
                return false;
            }

            var respBody = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(respBody);
            if (doc.RootElement.TryGetProperty("access_token", out var tokElem))
            {
                _accessToken = tokElem.GetString();
                if (!string.IsNullOrEmpty(_accessToken))
                {
                    _httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _accessToken);
                    Console.WriteLine($"[Handshake] Nhận Access Token thành công:{_accessToken}");
                    return true;
                }
            }

            Console.WriteLine("[Handshake] Không nhận được access_token từ server.");
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Handshake LỖI] {ex.Message}");
            return false;
        }
    }

    private void KhoiDongPipeServer()
    {
        Task.Run(async () =>
        {
            Console.WriteLine("[IPC] Đang lắng nghe kết nối từ Reader qua NamedPipe...");
            while (IsRunning)
            {
                var pipeServer = new NamedPipeServerStream(
                    PIPE_NAME,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly
                );

                try
                {
                    await pipeServer.WaitForConnectionAsync();
                    Console.WriteLine("[IPC] Reader đã kết nối Pipe.");
                    _ = Task.Run(() => XuLyDuLieuPipeAsync(pipeServer));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[IPC LỖI] {ex.Message}");
                }
                await Task.Delay(5);
            }
        });
    }

    private async Task XuLyDuLieuPipeAsync(NamedPipeServerStream pipe)
    {
        try
        {
            using var reader = new PipeReader(pipe, Encoding.UTF8);
            string jsonString = await reader.ReadToEndAsync('\0');
            if (string.IsNullOrWhiteSpace(jsonString)) return;

            jsonString = jsonString.Trim('\0', '\r', '\n', ' ');

            using var doc = JsonDocument.Parse(jsonString);
            if (doc.RootElement.TryGetProperty("type", out var typeElem))
            {
                string type = typeElem.GetString() ?? "";
                if (type == "register")
                {
                    string readerName = doc.RootElement.GetProperty("reader").GetString() ?? "Unknown";

                    lock (_lock)
                    {
                        if (_readerPipes.ContainsKey(readerName))
                        {
                            Console.WriteLine($"[IPC] Reader {readerName} đã đăng ký pipe {_readerPipes[readerName]}, bỏ qua.");
                            return;
                        }
                    }

                    string newPipeName = $"Pipe_{readerName}_{Guid.NewGuid():N}".Substring(0, 26);

                    Console.WriteLine($"[IPC] Reader {readerName} đăng ký -> tạo pipe {newPipeName}");
                    bool sent = false;
                    for (int attempt = 0; attempt < 5 && !sent; attempt++)
                    {
                        sent = await TrySendPipeResponseToReaderAsync($"{readerName}_Resp", newPipeName, 1000);
                        if (!sent)
                        {
                            await Task.Delay(200);
                        }
                    }

                    if (!sent)
                    {
                        Console.WriteLine($"[IPC] Không thể gửi phản hồi tới {readerName}_Resp sau nhiều lần, bỏ qua đăng ký tạm thời.");
                        return;
                    }

                    lock (_lock)
                        _readerPipes[readerName] = newPipeName;

                    _ = ListenPipeReaderAsync(newPipeName, readerName);
                    return;
                }
            }

            var payload = JsonSerializer.Deserialize<TagDataPayload>(jsonString, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (payload != null)
                await GuiEpcLenServer(payload);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[IPC LỖI] {ex.Message}");
        }
        finally
        {
            try
            {
                pipe.Dispose();
            }
            catch { }
        }
    }

    private async Task<bool> TrySendPipeResponseToReaderAsync(string responsePipeName, string message, int timeoutMs)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", responsePipeName, PipeDirection.Out);
            var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(timeoutMs, cts.Token); // will throw on timeout
            byte[] data = Encoding.UTF8.GetBytes(message + "\0");
            await client.WriteAsync(data, 0, data.Length, cts.Token);
            await client.FlushAsync(cts.Token);
            Console.WriteLine($"[IPC] Gửi phản hồi pipe riêng '{message}' tới {responsePipeName}");
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[IPC] Gửi phản hồi tới {responsePipeName} thất bại: {ex.Message}");
            return false;
        }
    }

    private async Task ListenPipeReaderAsync(string pipeName, string readerName)
    {
        Console.WriteLine($"[IPC] Đang lắng nghe pipe riêng cho {readerName}: {pipeName}");

        await Task.Run(async () =>
        {
            while (IsRunning)
            {
                using var server = new NamedPipeServerStream(pipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                try
                {
                    await server.WaitForConnectionAsync();

                    using var sr = new StreamReader(server, Encoding.UTF8);
                    string json = await sr.ReadToEndAsync();
                    if (string.IsNullOrWhiteSpace(json)) continue;

                    json = json.Trim('\0', '\r', '\n', ' ');

                    var tag = JsonSerializer.Deserialize<TagDataPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (tag != null)
                    {
                        Console.WriteLine($"[{readerName}] ➜ EPC: {tag.EPC}");
                        await GuiEpcLenServer(tag);
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[IPC {readerName}] lỗi: {ex.Message}");
                    await Task.Delay(200);
                }
            }
        });
    }

    private async Task GuiEpcLenServer(TagDataPayload payload)
    {
        if (!string.IsNullOrEmpty(_accessToken) && _httpClient.BaseAddress != null)
        {
            try
            {
                var body = new { epc = payload.EPC, reader = payload.ReaderSerial, ts = payload.Timestamp };
                var json = JsonSerializer.Serialize(body);
                var content = new StringContent(json, Encoding.UTF8, "application/json");

                var resp = await _httpClient.PostAsync("/events/tag_entry/", content);

                if (resp.IsSuccessStatusCode)
                {
                    Console.WriteLine($"[REPORT] EPC {payload.EPC} đã gửi thành công lên Server.");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[REPORT LỖI] {ex.Message}");
            }
        }
        else
        {
            Console.WriteLine($"[OFFLINE] Nhận EPC {payload.EPC} từ Reader {payload.ReaderSerial} (chưa kết nối server).");
        }
    }

    public async Task RunAsync()
    {
        Console.WriteLine("[INFO] Khởi động Controller...");

        var daPhatHien = await TimServerQuaZeroconf("_nsp._tcp.local.");
        if (daPhatHien)
        {
            var daHandshake = await ThucHienHandshakeAsync();
            if (!daHandshake)
                Console.WriteLine("[INFO] Handshake thất bại. Chạy chế độ offline.");
        }
        else
        {
            Console.WriteLine("[INFO] Không tìm thấy Server Zeroconf. Chạy offline.");
        }

        KhoiDongPipeServer();

        _mockReader = new CF600Controller("MOCK-READER-1");
        var ketNoi = _mockReader.Connect();
        Console.WriteLine($"[CF600] Kết nối Reader: {ketNoi}");
        if (ketNoi == WindowsFormsApp1.ResponseCode.RFID_IsConnected)
        {
            var batDau = _mockReader.StartInventory();
            Console.WriteLine($"[CF600] Bắt đầu Inventory: {batDau}");
        }

        Console.WriteLine("\n[INFO] IPC Server đang chạy. Nhấn Ctrl+C để thoát.");

        while (IsRunning)
            await Task.Delay(1000);

        _mockReader?.Dispose();
        Console.WriteLine("[INFO] Đã dọn dẹp Controller và Reader.");
    }

    public static string LayDiaChiIP()
    {
        try
        {
            var host = Dns.GetHostEntry(Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
                    return ip.ToString();
            }

            using (Socket socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0))
            {
                socket.Connect("8.8.8.8", 65530);
                var endPoint = socket.LocalEndPoint as IPEndPoint;
                return endPoint?.Address.ToString() ?? "127.0.0.1";
            }
        }
        catch
        {
            return "127.0.0.1";
        }
    }
}

public class PipeReader : IDisposable
{
    private readonly NamedPipeServerStream _pipe;
    private readonly Encoding _encoding;
    private readonly byte[] _buffer = new byte[4096];

    public PipeReader(NamedPipeServerStream pipe, Encoding encoding)
    {
        _pipe = pipe;
        _encoding = encoding;
    }

    public async Task<string> ReadToEndAsync(char terminator)
    {
        using (var ms = new MemoryStream())
        {
            int bytesRead;
            while ((bytesRead = await _pipe.ReadAsync(_buffer, 0, _buffer.Length)) > 0)
            {
                ms.Write(_buffer, 0, bytesRead);
                for (int i = 0; i < bytesRead; i++)
                {
                    if (_buffer[i] == (byte)terminator)
                        return _encoding.GetString(ms.ToArray());
                }
            }
            return _encoding.GetString(ms.ToArray());
        }
    }

    public Task<string> ReadToEndAsync() => ReadToEndAsync('\0');

    public void Dispose() { }
}

public class TagDataPayload
{
    public string EPC { get; set; } = "";
    public string ReaderSerial { get; set; } = "";
    public DateTime Timestamp { get; set; }
}
