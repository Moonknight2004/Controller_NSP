using System;
using System.Threading;
using System.Threading.Tasks;

namespace UHFReader288Demo
{
    internal static class Program
    {
        static async Task Main(string[] args)
        {
            Console.OutputEncoding = System.Text.Encoding.UTF8;
            Console.WriteLine("[CF-E718 Init] Khởi tạo ứng dụng đọc RFID qua COM");

            try
            {
                await RunAppAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FATAL ERROR] Lỗi trong quá trình chạy: {ex.Message}");
            }

            Console.WriteLine("Ứng dụng kết thúc. Nhấn phím bất kỳ để thoát...");
            Console.ReadKey();
        }

        private static async Task RunAppAsync()
        {
            var reader = new CFE718Controller("READER-CFE718");

            Console.WriteLine("[ReaderApp] Khởi động đầu đọc RFID CF-E718");
            Console.WriteLine("[INFO] Đang kết nối đầu đọc qua cổng COM");

            ResponseCode result = reader.ConnectCom(1);

            if (result == ResponseCode.RFID_IsConnected)
            {
                Console.WriteLine("[SUCCESS] Kết nối COM thành công với CF-E718.");
                reader.GetAndDisplayReaderInfo();
                Console.WriteLine("\nBắt đầu Inventory (đọc thẻ EPC)");
                uint inventoryResult = reader.StartInventory();

                if (inventoryResult == 0)
                {
                    Console.WriteLine("Reader đang quét và gửi EPC lên NamedPipe 'RFIDController'.");
                    Console.WriteLine("Đang chờ 30 giây để đọc dữ liệu thẻ");
                    await Task.Delay(30000);

                    reader.StopInventory();
                    Console.WriteLine("Đã dừng Inventory.");
                }
                else
                {
                    Console.WriteLine($"[ERROR] Không thể khởi động Inventory. Mã lỗi: {inventoryResult}");
                }
            }
            else
            {
                Console.WriteLine($"[FAILURE] Kết nối tới COM thất bại.");
                Console.WriteLine($"Mã lỗi: {result}. Hãy kiểm tra lại kết nối USB/COM của đầu đọc.");
            }
            reader.Dispose();
            Console.WriteLine("\nReader đã dừng và giải phóng tài nguyên.");
        }
    }
}