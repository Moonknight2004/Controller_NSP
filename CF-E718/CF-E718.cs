using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using System.Text.Json;
using System.IO.Pipes;
using System.IO;
using System.Collections.Concurrent;

namespace UHFReader288Demo
{
    public class ReaderInfoPayload
    {
        public string Type { get; set; } = "ReaderInfo";
        public string ReaderSerial { get; set; } = string.Empty;
        public string SoftwareVersion { get; set; } = string.Empty;
        public string ReaderType { get; set; } = string.Empty;
        public string ModuleInfo { get; set; } = string.Empty;
        public byte MaxPower { get; set; }
        public List<AntennaInfo> AntennaStatuses { get; set; } = new List<AntennaInfo>();
    }

    public class AntennaInfo
    {
        public byte AntID { get; set; }
        public bool IsActive { get; set; }
        public byte Power { get; set; }
        public int ErrorResult { get; set; } = 0;
        public string Status { get { return IsActive ? "Hoạt động" : "Không hoạt động"; } }
        public int TagCount { get; set; } = 0;
    }

    public enum ResponseCode
    {
        RFID_IsConnected,
        E_Khong_phat_hien_rfid_reader,
        E_Khong_ket_noi_duoc_rfid_reader,
        Ghi_ma_the_thanh_cong,
        E_Ghi_the_khong_thanh_cong,
        E_Khong_hop_le,
        ERROR_INVALID_HANDLE = 0x07
    }

    public class ReaderException : Exception
    {
        public int ErrorCode { get; private set; }
        public ReaderException(int errorCode) : base($"Reader API Error: {errorCode}") => ErrorCode = errorCode;
        public const int ERROR_SUCCESS = 0;
    }

    public class TagDataPayload
    {
        public string EPC { get; set; } = string.Empty;
        public string ReaderSerial { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }


    public class CFE718Controller : IDisposable
    {
        private readonly object locker = new object();
        private CancellationTokenSource? _inventoryCts;
        private HashSet<string> _uniqueEpcs = new HashSet<string>();
        private ConcurrentDictionary<byte, int> _antennaTagCounts = new ConcurrentDictionary<byte, int>();
        private readonly ConcurrentDictionary<string, HashSet<byte>> _epcAntennaMap = new();
        private int _portHandle = -1;
        private byte _comAddr = 0xFF;
        private bool isConnected = false;
        private bool isInventoryRunning = false;
        private readonly string ReaderSerial;
        private readonly RfidTagCallBack _callback;

        private const string DEMO_PASSWORD_HEX = "00000000";
        private const string PIPE_NAME = "RFIDController";
        private string _readerPipeName = "";
        private bool _isRegistered = false;

        public bool IsConnected { get { lock (locker) { return isConnected; } } }
        public bool IsInventoryRunning { get { lock (locker) { return isInventoryRunning; } } }

        public CFE718Controller(string serial)
        {
            ReaderSerial = serial;
            _callback = new RfidTagCallBack(OnTagReceived);
            Console.WriteLine($"[CF718 Init] Reader Service {serial} khởi tạo.");
        }


        public ResponseCode ConnectCom(int comNum = 1)
        {
            lock (locker)
            {
                if (isConnected)
                    return ResponseCode.RFID_IsConnected;

                byte comAddr = 0xFF;
                int handle = -1;
                byte baud = 5;

                Console.WriteLine($"[CF-E718] Đang kết nối COM{comNum} ...");
                int result = RWDev.OpenComPort(comNum, ref comAddr, baud, ref handle);
                if (result != 0)
                {
                    Console.WriteLine($"[CF-E718] Không thể mở COM{comNum}. Mã lỗi: {result}");
                    return ResponseCode.E_Khong_ket_noi_duoc_rfid_reader;
                }

                _portHandle = handle;
                _comAddr = comAddr;
                isConnected = true;
                Console.WriteLine($"[CF-E718] Kết nối COM{comNum} thành công!");
                return ResponseCode.RFID_IsConnected;
            }
        }
        public ResponseCode Connect(string ipAddress, int port)
        {
            lock (locker)
            {
                if (isConnected) return ResponseCode.RFID_IsConnected;

                byte tempComAddr = 0xFF;
                int tempHandle = -1;

                int res = RWDev.OpenNetPort(port, ipAddress, ref tempComAddr, ref tempHandle);
                if (res != 0)
                    return ResponseCode.E_Khong_ket_noi_duoc_rfid_reader;

                _comAddr = tempComAddr;
                _portHandle = tempHandle;
                isConnected = true;

                Console.WriteLine($"[CF718] Kết nối thành công TCP/IP ({ipAddress}:{port}).");
                return ResponseCode.RFID_IsConnected;
            }
        }

        public ResponseCode ConnectUSB()
        {
            lock (locker)
            {
                if (isConnected) return ResponseCode.RFID_IsConnected;

                byte comAddr = 0xFF;
                int handle = -1;

                int res = RWDev.OpenUSBPort(ref comAddr, ref handle);
                if (res != 0)
                    return ResponseCode.E_Khong_ket_noi_duoc_rfid_reader;

                _comAddr = comAddr;
                _portHandle = handle;
                isConnected = true;

                Console.WriteLine($"[CF718] Kết nối USB thành công.");
                return ResponseCode.RFID_IsConnected;
            }
        }

        public uint StartInventory()
        {
            lock (locker)
            {
                if (!isConnected) return (uint)ResponseCode.ERROR_INVALID_HANDLE;
                if (isInventoryRunning) return ReaderException.ERROR_SUCCESS;

                _antennaTagCounts.Clear();
                _uniqueEpcs.Clear();
                isInventoryRunning = true;
                _inventoryCts = new CancellationTokenSource();

                var activeAntennas = RWDev.GetAntennaPowerStatus(_comAddr, _portHandle)
                    .Where(a => a.Power > 0)
                    .Select(a => a.AntID)
                    .ToList();

                if (activeAntennas.Count == 0)
                {
                    Console.WriteLine("[CF718 WARNING] Không có anten nào đang hoạt động.");
                    return 1;
                }

                Console.WriteLine($"[CF718] Bắt đầu Inventory — quét {activeAntennas.Count} anten đang hoạt động...");

                Task.Run(async () =>
                {
                    try
                    {
                        byte comAdr = _comAddr;

                        while (!_inventoryCts.Token.IsCancellationRequested)
                        {
                            foreach (byte ant in activeAntennas)
                            {
                                if (_inventoryCts.Token.IsCancellationRequested)
                                    break;
                                byte antCfg0 = (byte)(1 << (ant - 1));
                                byte antCfg1 = 0x00;
                                byte setOnce = 0x00;
                                int setAntRet = RWDev.SetAntenna(ref comAdr, setOnce, antCfg1, antCfg0, _portHandle);
                                if (setAntRet != 0)
                                {
                                    Console.WriteLine($"[CF718] Lỗi chọn ANT{ant}: {setAntRet}");
                                    await Task.Delay(50);
                                    continue;
                                }
                                byte[] pEPCList = new byte[4096];
                                byte QValue = 4;
                                byte Session = 0;
                                byte MaskMem = 0;
                                byte[] MaskAdr = new byte[2];
                                byte MaskLen = 0;
                                byte[] MaskData = new byte[256];
                                byte MaskFlag = 0;
                                byte AdrTID = 0;
                                byte LenTID = 0;
                                byte TIDFlag = 0;
                                byte Target = 0;
                                byte InAnt = 0;
                                byte Scantime = 20;
                                byte FastFlag = 0;

                                byte antId = 0;
                                int totalLen = 0;
                                int cardNum = 0;

                                int invRet = RWDev.Inventory_G2(ref comAdr,
                                    QValue, Session, MaskMem, MaskAdr, MaskLen, MaskData, MaskFlag,
                                    AdrTID, LenTID, TIDFlag, Target, InAnt, Scantime, FastFlag,
                                    pEPCList, ref antId, ref totalLen, ref cardNum, _portHandle);

                                if (invRet == 0 && cardNum > 0)
                                {
                                    ParseEPCList(pEPCList, totalLen, ant);
                                }
                                else if (invRet == 248)
                                {
                                    Console.WriteLine($"[CF718] ANT{ant}: Inventory đang bận (248) — chờ kết thúc...");
                                    await Task.Delay(100);
                                }
                                else if (invRet != 0)
                                {
                                    Console.WriteLine($"[CF718] Inventory lỗi (ANT{ant}) mã={invRet}");
                                }

                                await Task.Delay(150);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[CF718 Inventory Loop Error] {ex.Message}");
                    }
                }, _inventoryCts.Token);

                return ReaderException.ERROR_SUCCESS;
            }
        }

        private void ParseEPCList(byte[] data, int totalLen, byte ant)
        {
            try
            {
                int pos = 0;
                while (pos + 1 < totalLen)
                {
                    int epcLen = data[pos];
                    if (epcLen <= 0 || pos + 1 + epcLen > totalLen)
                        break;

                    string epc = BitConverter.ToString(data, pos + 1, epcLen).Replace("-", "");
                    pos += (epcLen + 1);

                    lock (locker)
                    {
                        if (!_uniqueEpcs.Add(epc)) continue;
                    }
                    _antennaTagCounts.AddOrUpdate(ant, 1, (k, v) => v + 1);
                    Console.WriteLine($"[{ReaderSerial}] EPC đọc được: {epc} | ANT: {ant}");
                    _ = SendEpcToControllerAsync(epc);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[ParseEPCList ERROR] {ex.Message}");
            }
        }


        private async Task ListenForTags(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
                await Task.Delay(100);
        }

        private void OnTagReceived(RFIDTag tag)
        {
            if (tag.UID == null || tag.UID.Length == 0) return;

            string epc = RWDev.ByteArrayToHexString(tag.UID).Trim();
            if (string.IsNullOrEmpty(epc)) return;

            byte ant = tag.ANT;
            lock (locker)
            {
                if (!_uniqueEpcs.Add(epc)) return;
            }

            _antennaTagCounts.AddOrUpdate(ant, 1, (k, v) => v + 1);
            Console.WriteLine($"[{ReaderSerial}] EPC đọc được: {epc} | ANT: {ant} | RSSI: {tag.RSSI}");
            _ = SendEpcToControllerAsync(epc);
        }


        public uint StopInventory()
        {
            lock (locker)
            {
                if (!isConnected) return ReaderException.ERROR_SUCCESS;
                if (!isInventoryRunning) return ReaderException.ERROR_SUCCESS;

                _inventoryCts?.Cancel();
                _inventoryCts = null;

                byte comAdr = _comAddr;
                RWDev.StopInventory(ref comAdr, _portHandle);

                isInventoryRunning = false;
                Console.WriteLine("[CF718] Đã dừng Inventory.");
                return ReaderException.ERROR_SUCCESS;
            }
        }

        private async Task SendEpcToControllerAsync(string epc)
        {
            try
            {
                if (!_isRegistered)
                {
                    try
                    {
                        using (var responsePipe = new NamedPipeServerStream($"{ReaderSerial}_Resp",
                                PipeDirection.In,
                                1,
                                PipeTransmissionMode.Byte,
                                PipeOptions.Asynchronous))
                        {
                            var registerInfo = new { type = "register", reader = ReaderSerial };
                            await SendPipeMessageAsync(PIPE_NAME, registerInfo, 5000);

                            await responsePipe.WaitForConnectionAsync();

                            using (var sr = new StreamReader(responsePipe, Encoding.UTF8))
                            {
                                string? newPipe = (await sr.ReadToEndAsync())?.Trim('\0', '\r', '\n', ' ');
                                if (!string.IsNullOrEmpty(newPipe))
                                {
                                    _readerPipeName = newPipe;
                                    _isRegistered = true;
                                    Console.WriteLine($"[{ReaderSerial}] Đã nhận pipe riêng: {_readerPipeName}");
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[{ReaderSerial}] Đăng ký pipe lỗi: {ex.Message}");
                        return;
                    }
                }

                if (!string.IsNullOrEmpty(_readerPipeName))
                {
                    var payload = new TagDataPayload
                    {
                        EPC = epc,
                        ReaderSerial = ReaderSerial,
                        Timestamp = DateTime.UtcNow
                    };

                    Console.WriteLine($"[{ReaderSerial}] Gửi EPC qua {_readerPipeName}: {epc}");
                    await SendPipeMessageAsync(_readerPipeName, payload, 2000);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[{ReaderSerial}] IPC lỗi: {ex.Message}");
            }
        }

        private async Task SendPipeMessageAsync(string pipeName, object data, int timeoutMs = 1000)
        {
            try
            {
                using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
                await pipe.ConnectAsync(timeoutMs);

                string json = JsonSerializer.Serialize(data) + "\0";
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                await pipe.WriteAsync(bytes, 0, bytes.Length);
                await pipe.FlushAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Pipe:{pipeName}] Send lỗi: {ex.Message}");
            }
        }

        public ResponseCode WriteTag(byte memBank, ushort wordAddr, string hexData)
        {
            if (!isConnected) return ResponseCode.E_Khong_ket_noi_duoc_rfid_reader;

            byte[] data;
            try { data = RWDev.HexStringToByteArray(hexData); }
            catch { return ResponseCode.E_Khong_hop_le; }

            if (data == null || data.Length == 0 || data.Length % 2 != 0)
                return ResponseCode.E_Khong_hop_le;

            byte wNum = (byte)(data.Length / 2);
            byte[] pwd = RWDev.HexStringToByteArray(DEMO_PASSWORD_HEX);
            byte[] mask = { 0, 0, 0, 0 };
            byte comAdr = _comAddr;
            int err = 0;

            bool wasRunning = isInventoryRunning;
            if (wasRunning) StopInventory();

            int res = RWDev.WriteData_G2(ref comAdr, null, wNum, 0x00,
                                    memBank, (byte)wordAddr,
                                    data, pwd, 0, mask, 0, mask,
                                    ref err, _portHandle);

            if (wasRunning) StartInventory();

            if (res == 0 && err == 0)
            {
                Console.WriteLine("[CF718] Ghi thẻ thành công.");
                return ResponseCode.Ghi_ma_the_thanh_cong;
            }
            else
            {
                Console.WriteLine($"[CF718] Ghi thẻ thất bại: res={res}, err={err}");
                return ResponseCode.E_Ghi_the_khong_thanh_cong;
            }
        }
        public void GetAndDisplayReaderInfo()
        {
            if (!isConnected)
            {
                Console.WriteLine("Lỗi kết nối: Vui lòng kết nối đầu đọc trước.");
                return;
            }

            byte comAddr = _comAddr;
            var infoPayload = new ReaderInfoPayload { ReaderSerial = this.ReaderSerial };

            byte[] serialNoBytes = new byte[12];
            int serialResult = RWDev.GetSeriaNo(ref comAddr, serialNoBytes, _portHandle);
            infoPayload.ReaderSerial = (serialResult == 0) ? RWDev.ByteArrayToHexString(serialNoBytes) : "N/A (Lỗi: " + serialResult + ")";

            byte[] versionInfo = new byte[2];
            byte readerType = 0; byte trType = 0; byte dmaxfre = 0; byte dminfre = 0;
            byte powerdBm = 0; byte scanTime = 0; byte antNum = 0; byte beepEn = 0;
            byte outputRep = 0; byte checkAnt = 0;

            int infoResult = RWDev.GetReaderInformation(ref comAddr, versionInfo,
                                                        ref readerType, ref trType, ref dmaxfre, ref dminfre,
                                                        ref powerdBm, ref scanTime, ref antNum, ref beepEn,
                                                        ref outputRep, ref checkAnt, _portHandle);

            if (infoResult == 0)
            {
                infoPayload.SoftwareVersion = $"{versionInfo[0]}.{versionInfo[1]}";
                infoPayload.ReaderType = $"{readerType} (0x{readerType.ToString("X2")})";
                infoPayload.MaxPower = powerdBm;

                int setPowerResult = RWDev.SetRfPower(ref comAddr, powerdBm, _portHandle);

                if (setPowerResult == 0)
                {
                    Console.WriteLine($"[INFO] Đã thiết lập công suất RF {powerdBm} dBm thành công cho TẤT CẢ cổng.");
                }
                else
                {
                    Console.WriteLine($"[WARNING] Không thể thiết lập công suất RF ({powerdBm} dBm). Mã lỗi: {setPowerResult}. Lỗi 55 có thể vẫn xảy ra.");
                }
            }
            else
            {
                Console.WriteLine($"[ERROR] Lấy thông tin chung (GetReaderInformation) thất bại. Mã lỗi: **{infoResult}**");
            }

            byte[] moduleInfoBytes = new byte[32];
            int moduleResult = RWDev.GetModuleVersion(ref comAddr, moduleInfoBytes, _portHandle);

            infoPayload.ModuleInfo = (moduleResult == 0)
                ? Encoding.ASCII.GetString(moduleInfoBytes).TrimEnd('\0', ' ').Trim()
                : $"Lỗi Module (Mã: {moduleResult}). Dữ liệu thô: {RWDev.ByteArrayToHexString(moduleInfoBytes)}";
            var antennaStatusList = RWDev.GetAntennaPowerStatus(comAddr, _portHandle);
            infoPayload.AntennaStatuses = new List<AntennaInfo>();

            if (antennaStatusList == null || antennaStatusList.Count == 0)
            {
                Console.WriteLine("[WARNING] Không lấy được danh sách anten hoặc thiết bị không hỗ trợ lệnh GetAntennaPowerStatus().");
            }
            else
            {
                int index = 0;
                foreach (var a in antennaStatusList)
                {
                    try
                    {
                        var ai = new AntennaInfo
                        {
                            AntID = a.AntID,
                            Power = a.Power,
                            IsActive = a.Power > 0,

                            TagCount = _antennaTagCounts.TryGetValue(a.AntID, out var cnt) ? cnt : 0
                        };
                        infoPayload.AntennaStatuses.Add(ai);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[ERROR] Lỗi khi đọc thông tin anten index={index}: {ex.Message}");
                    }
                    index++;
                }
            }

            Console.WriteLine("\n=== Thông tin Đầu đọc chi tiết ===");
            Console.WriteLine($"- Serial Number: {infoPayload.ReaderSerial}");
            Console.WriteLine($"- Software Version: {infoPayload.SoftwareVersion}");
            Console.WriteLine($"- Reader Type (Model Code): {infoPayload.ReaderType}");
            Console.WriteLine($"- Max Power (dBm): {infoPayload.MaxPower}");
            Console.WriteLine($"\n--- Thông tin Module/Phần cứng ---");
            Console.WriteLine($"- Module Info (Thô): {infoPayload.ModuleInfo}");

            Console.WriteLine("\n=== Trạng thái Antenna (Vật lý) ===");
            Console.WriteLine("No.\tAntenna\tPower\tStatus\t\tTagCount");
            int idx = 1;
            foreach (var ant in infoPayload.AntennaStatuses)
            {
                Console.WriteLine($"{idx}\tANT{ant.AntID}\t{ant.Power}\t{ant.Status}\t\t{ant.TagCount}");
                if (ant.ErrorResult != 0)
                {
                    Console.WriteLine($"  [Lỗi truy vấn: {ant.ErrorResult}]");
                }
                idx++;
            }

            if (isInventoryRunning)
            {
                Console.WriteLine("\n--- Tổng quan đọc thẻ theo cổng (Inventory đang chạy) ---");
                Console.WriteLine("Antenna\tTagCount");
                foreach (var kv in _antennaTagCounts.OrderBy(k => k.Key))
                {
                    Console.WriteLine($"ANT{kv.Key}\t{kv.Value}");
                }
            }
        }

        public List<AntennaInfo> GetPhysicalAntennaList()
        {
            if (!isConnected) return new List<AntennaInfo>();

            byte comAddr = _comAddr;
            var list = new List<AntennaInfo>();
            var powerList = RWDev.GetAntennaPowerStatus(comAddr, _portHandle);
            foreach (var p in powerList)
            {
                list.Add(new AntennaInfo
                {
                    AntID = p.AntID,
                    Power = p.Power,
                    IsActive = p.Power > 0,
                    TagCount = _antennaTagCounts.TryGetValue(p.AntID, out var cnt) ? cnt : 0
                });
            }
            return list;
        }

        public void Dispose()
        {
            lock (locker)
            {
                StopInventory();
                if (isConnected && _portHandle != -1)
                {
                    try { RWDev.CloseUSBPort(_portHandle); }
                    catch { RWDev.CloseNetPort(_portHandle); }
                    _portHandle = -1;
                }
                isConnected = false;
            }
            GC.SuppressFinalize(this);
        }

    }
}
