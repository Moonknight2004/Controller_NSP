using System;
using System.Linq;
using System.Threading.Tasks;
using Zeroconf;

public class ZeroconfDiscovery
{
    public static async Task<(bool found, string host, int port)> DiscoverServerAsync(string serviceType)
    {
        try
        {
            Console.WriteLine($"[*] Đang tìm kiếm Server API ({serviceType})...");

            // Tìm tất cả các service đang quảng bá trong mạng LAN
            var responses = await ZeroconfResolver.ResolveAsync(serviceType);

            if (responses == null || responses.Count == 0)
            {
                Console.WriteLine("[Zeroconf] Không tìm thấy server nào quảng bá service này.");
                return (false, "", 0);
            }

            foreach (var resp in responses)
            {
                var service = resp.Services.Values.FirstOrDefault();
                if (service != null)
                {
                    var host = resp.IPAddress;
                    var port = service.Port;

                    Console.WriteLine($"[Zeroconf] Đã tìm thấy Server tại: {host}:{port}");
                    return (true, host, port);
                }
            }

            Console.WriteLine("[Zeroconf] Không tìm thấy Server hợp lệ.");
            return (false, "", 0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Zeroconf ERROR] {ex.Message}");
            return (false, "", 0);
        }
    }
}
  
