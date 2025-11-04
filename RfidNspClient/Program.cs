using System;
using System.Threading.Tasks;


class Program
{
    public static async Task Main(string[] args)
    {
        Console.WriteLine("[+] Starting RFID Controller Client (C#)");
        
        var controller = new RFIDController();
        
        try
        {
            Console.CancelKeyPress += (sender, eventArgs) =>
            {
                controller.IsRunning = false;
                eventArgs.Cancel = true; 
                Console.WriteLine("\n[Ctrl+C] Đã nhận lệnh dừng...");
            };

            await controller.RunAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FATAL ERROR] Ứng dụng gặp lỗi nghiêm trọng: {ex.Message}");
        }
    }
}