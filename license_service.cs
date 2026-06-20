using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Threading;

public class LicenseService : ServiceBase
{
    private TcpListener _listener;
    private Thread _listenerThread;
    private volatile bool _running;
    private static readonly string LOG_DIR = @"C:\logs";
    private static readonly object _logLock = new object();
    private static long _totalConnections = 0;
    private static long _activeConnections = 0;
    private static long _totalPacketsIn = 0;
    private static long _totalPacketsOut = 0;
    private static long _totalBytesIn = 0;
    private static long _totalBytesOut = 0;
    private static long _totalErrors = 0;
    private static long _approvedLicenses = 0;
    private static long _fallbackResponses = 0;
    private Timer _heartbeatTimer;
    private static readonly int MAX_ACTIVE_CONNECTIONS = 50;
    private static readonly int INITIAL_READ_TIMEOUT_MS = 30000;

    // MaxUsers constant: 9999 (0x270F)
    private const int MAX_USERS = 9999;

    public LicenseService()
    {
        ServiceName = "MuDevsLicense";
        CanStop = true;
        CanPauseAndContinue = false;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            if (!Directory.Exists(LOG_DIR))
                Directory.CreateDirectory(LOG_DIR);
        }
        catch (Exception ex)
        {
            EventLog.WriteEntry("Failed to create log directory: " + ex.Message, System.Diagnostics.EventLogEntryType.Error);
        }

        Log("INFO", "========================================");
        Log("INFO", "  MuDevs License Service v2.0 STARTING");
        Log("INFO", "  PID: " + System.Diagnostics.Process.GetCurrentProcess().Id);
        Log("INFO", "  Port: 1235");
        Log("INFO", "  Log Dir: " + LOG_DIR);
        Log("INFO", "  Protocol: 0x16=16b | 0x0BCA pkt1=96b pkt2+=16b");
        Log("INFO", "========================================");

        // Ensure enough threads for concurrent connections
        ThreadPool.SetMinThreads(20, 20);

        _running = true;
        _listenerThread = new Thread(ListenerLoop);
        _listenerThread.IsBackground = true;
        _listenerThread.Start();

        // Heartbeat every 5 minutes to prove the service is alive
        _heartbeatTimer = new Timer(HeartbeatCallback, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

        Log("INFO", "Service started successfully. Listener thread launched.");
    }

    protected override void OnStop()
    {
        Log("INFO", "========================================");
        Log("INFO", "  SERVICE STOPPING");
        Log("INFO", "  Total Connections: " + _totalConnections);
        Log("INFO", "  Approved Licenses: " + _approvedLicenses);
        Log("INFO", "  Fallback Responses: " + _fallbackResponses);
        Log("INFO", "  Total Errors: " + _totalErrors);
        Log("INFO", "========================================");

        _running = false;
        if (_heartbeatTimer != null)
        {
            _heartbeatTimer.Dispose();
            _heartbeatTimer = null;
        }
        try { if (_listener != null) _listener.Stop(); } catch { }
        if (_listenerThread != null) _listenerThread.Join(5000);
        Log("INFO", "Service stopped.");
    }

    private void HeartbeatCallback(object state)
    {
        Log("HEARTBEAT",
            string.Format("ALIVE | Conns: {0} (active: {1}) | Approved: {2} | Fallback: {3} | PktsIn: {4} PktsOut: {5} | BytesIn: {6} BytesOut: {7} | Errors: {8} | Threads: {9} | Mem: {10}MB",
                _totalConnections,
                _activeConnections,
                _approvedLicenses,
                _fallbackResponses,
                _totalPacketsIn,
                _totalPacketsOut,
                _totalBytesIn,
                _totalBytesOut,
                _totalErrors,
                System.Diagnostics.Process.GetCurrentProcess().Threads.Count,
                GC.GetTotalMemory(false) / (1024 * 1024)
            ));
    }

    private void ListenerLoop()
    {
        while (_running)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Any, 1235);
                _listener.Start();
                Log("INFO", "TCP Listener started on 0.0.0.0:1235");

                while (_running)
                {
                    try
                    {
                        if (!_listener.Pending())
                        {
                            Thread.Sleep(100);
                            continue;
                        }

                        // Connection limit guard
                        if (Interlocked.Read(ref _activeConnections) >= MAX_ACTIVE_CONNECTIONS)
                        {
                            Log("WARN", string.Format("Connection limit reached ({0}/{1}), rejecting", _activeConnections, MAX_ACTIVE_CONNECTIONS));
                            TcpClient rejected = _listener.AcceptTcpClient();
                            try { rejected.Close(); } catch { }
                            Thread.Sleep(500);
                            continue;
                        }

                        TcpClient client = _listener.AcceptTcpClient();
                        long connId = Interlocked.Increment(ref _totalConnections);
                        Interlocked.Increment(ref _activeConnections);

                        string remoteEP = "unknown";
                        try { remoteEP = client.Client.RemoteEndPoint.ToString(); } catch { }

                        Log("CONNECT", string.Format("#{0} New connection from {1} (active: {2})", connId, remoteEP, _activeConnections));

                        ThreadPool.QueueUserWorkItem(delegate(object o)
                        {
                            HandleClient(client, connId, remoteEP);
                        });
                    }
                    catch (SocketException sex)
                    {
                        if (!_running) break;
                        Interlocked.Increment(ref _totalErrors);
                        Log("ERROR", "SocketException in listener loop: " + sex.Message + " | SocketErrorCode: " + sex.SocketErrorCode);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _totalErrors);
                        Log("ERROR", "Exception in listener loop: " + ex.GetType().Name + ": " + ex.Message);
                        Log("ERROR", "StackTrace: " + ex.StackTrace);
                        Thread.Sleep(1000);
                    }
                }

                Log("INFO", "Listener loop exited (_running = false).");
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _totalErrors);
                Log("FATAL", string.Format("ListenerLoop crashed: {0}: {1} — restarting in 5s", ex.GetType().Name, ex.Message));
                Log("FATAL", "StackTrace: " + ex.StackTrace);
                try { if (_listener != null) _listener.Stop(); } catch { }
                if (_running) Thread.Sleep(5000);
            }
        }
    }

    /// <summary>
    /// Build a 16-byte approval response matching real server format.
    /// Real server: C2 00 10 [byte3] 05 00 00 00 0F 27 00 00 00 00 00 00
    /// </summary>
    private static byte[] Build16ByteResponse(byte byte3)
    {
        byte[] resp = new byte[16];
        resp[0] = 0xC2;
        resp[1] = 0x00;
        resp[2] = 0x10; // Size = 16
        resp[3] = byte3; // Echo sequence byte from request
        resp[4] = 0x05;  // Approve status
        // resp[5..7] = 0x00
        resp[8] = 0x0F;  // MaxUsers low byte (9999 = 0x270F)
        resp[9] = 0x27;  // MaxUsers high byte
        // resp[10..15] = 0x00
        return resp;
    }

    /// <summary>
    /// Build a 96-byte initial auth response for 0x0BCA heartbeat.
    /// Real server echoes: header + command + serverType + approveCode + serial + tail.
    /// Format: C2 00 60 [byte3] [cmd 4b] [srvType 4b] [approve 4b] [serial_field 4b] [name 16b] [padding 28b] [serial 36b] [maxusers 4b] [zeros 4b]
    /// </summary>
    private static byte[] Build96ByteResponse(byte[] request, int requestLen)
    {
        byte[] resp = new byte[96];

        // Header
        resp[0] = 0xC2;
        resp[1] = 0x00;
        resp[2] = 0x60; // Size = 96
        resp[3] = request[3]; // Echo Byte3

        // Command (bytes 4-7) — echo from request
        Array.Copy(request, 4, resp, 4, 4);

        // ServerType (bytes 8-11) — echo from request
        Array.Copy(request, 8, resp, 8, 4);

        // Approve status at offset 12: 0x00000005
        resp[12] = 0x05;
        resp[13] = 0x00;
        resp[14] = 0x00;
        resp[15] = 0x00;

        // Copy serial_field (bytes 12-15 of request) to offset 16-19
        if (requestLen > 15)
            Array.Copy(request, 12, resp, 16, 4);

        // Copy server name "609" + padding (bytes 16-47 of request) to offset 20-51
        if (requestLen > 16)
        {
            int copyLen = Math.Min(requestLen - 16, 32);
            Array.Copy(request, 16, resp, 20, copyLen);
        }

        // Copy serial string (bytes 48-83 of request) to offset 52-87
        if (requestLen > 48)
        {
            int copyLen = Math.Min(requestLen - 48, 36);
            Array.Copy(request, 48, resp, 52, copyLen);
        }

        // Tail: MaxUsers (9999 = 0x270F) at offset 88
        resp[88] = 0x0F;
        resp[89] = 0x27;
        resp[90] = 0x00;
        resp[91] = 0x00;

        // Last 4 bytes zeros (offset 92-95)
        resp[92] = 0x00;
        resp[93] = 0x00;
        resp[94] = 0x00;
        resp[95] = 0x00;

        return resp;
    }

    private void HandleClient(TcpClient client, long connId, string remoteEP)
    {
        string connTag = string.Format("#{0} [{1}]", connId, remoteEP);
        int packetCount = 0;
        DateTime connStart = DateTime.Now;
        DateTime lastActivity = DateTime.Now;

        try
        {
            // Enable TCP KeepAlive to detect dead connections without killing idle ones
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                byte[] keepAlive = new byte[12];
                BitConverter.GetBytes((uint)1).CopyTo(keepAlive, 0);      // ON
                BitConverter.GetBytes((uint)60000).CopyTo(keepAlive, 4);  // 60s idle before probe
                BitConverter.GetBytes((uint)10000).CopyTo(keepAlive, 8);  // 10s probe interval
                client.Client.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
            }
            catch (Exception kaex)
            {
                Log("WARN", string.Format("{0} Failed to set TCP KeepAlive: {1}", connTag, kaex.Message));
            }

            Log("SESSION", string.Format("{0} Session start | ReceiveBuffer: {1} | SendBuffer: {2} | NoDelay: {3} | KeepAlive: ON (60s/10s)",
                connTag, client.ReceiveBufferSize, client.SendBufferSize, client.NoDelay));

            using (var stream = client.GetStream())
            {
                stream.ReadTimeout = INITIAL_READ_TIMEOUT_MS;
                byte[] buffer = new byte[8192];
                bool isApproved = false;

                Log("STREAM", string.Format("{0} Stream opened | ReadTimeout: {1}ms (will switch to infinite after first APPROVED)", connTag, INITIAL_READ_TIMEOUT_MS));

                while (client.Connected)
                {
                    int n = 0;
                    try
                    {
                        n = stream.Read(buffer, 0, buffer.Length);
                    }
                    catch (IOException ioex)
                    {
                        SocketException se = ioex.InnerException as SocketException;
                        bool isTimeout = (se != null && se.SocketErrorCode == SocketError.TimedOut);
                        if (isTimeout && !isApproved)
                        {
                            Log("TIMEOUT", string.Format("{0} Initial read timeout after {1} packets (client never sent data)", connTag, packetCount));
                        }
                        else
                        {
                            Log("READ_ERR", string.Format("{0} Read failed after {1} packets: {2}", connTag, packetCount, ioex.Message));
                            if (ioex.InnerException != null)
                                Log("READ_ERR", string.Format("{0} InnerException: {1}: {2}", connTag, ioex.InnerException.GetType().Name, ioex.InnerException.Message));
                            Interlocked.Increment(ref _totalErrors);
                        }
                        break;
                    }

                    if (n <= 0)
                    {
                        Log("DISCONNECT", string.Format("{0} Client sent 0 bytes (graceful close) after {1} packets", connTag, packetCount));
                        break;
                    }

                    packetCount++;
                    Interlocked.Increment(ref _totalPacketsIn);
                    Interlocked.Add(ref _totalBytesIn, n);

                    // Log incoming packet
                    Log("RECV", string.Format("{0} Packet #{1} | {2} bytes | Header: {3}",
                        connTag, packetCount, n, HexDump(buffer, 0, Math.Min(n, 32))));

                    if (n <= 256)
                        Log("RECV_HEX", string.Format("{0} Full data: {1}", connTag, HexDump(buffer, 0, n)));

                    if (n >= 12 && buffer[0] == 0xC2)
                    {
                        int reqSize = (buffer[1] << 8) | buffer[2];
                        byte byte3 = buffer[3]; // Sequence/counter byte
                        int command = BitConverter.ToInt32(buffer, 4);
                        int serverTypeId = BitConverter.ToInt32(buffer, 8);

                        string serial = "";
                        if (n >= 84)
                        {
                            try
                            {
                                // Serial is at offset 48, 36 bytes (null-terminated)
                                int serialStart = 48;
                                int serialEnd = serialStart;
                                while (serialEnd < n && serialEnd < serialStart + 36 && buffer[serialEnd] != 0x00) serialEnd++;
                                if (serialEnd > serialStart)
                                    serial = Encoding.ASCII.GetString(buffer, serialStart, serialEnd - serialStart);
                            }
                            catch { serial = "parse_error"; }
                        }

                        Log("REQUEST", string.Format("{0} C2 Packet | ReqSize: {1} | Command: 0x{2:X8} | ServerTypeID: {3} | Byte3: 0x{4:X2} | Serial: {5}",
                            connTag, reqSize, command, serverTypeId, byte3, serial));

                        byte[] resp;

                        // ============================================================
                        // PROTOCOL v2.1 — Byte3 is the discriminator, NOT the command
                        //
                        // Byte3 = 0x00 → Initial auth → 96-byte echo-back response
                        //   (Real server sends 96b for 0x0BCA Byte3=0x00)
                        //   (Cracked GS sends 0x16 with Byte3=0x00 = needs 96b too)
                        //
                        // Byte3 = 0x01+ → Re-validation → 16-byte compact response
                        //   (Real server sends 16b for 0x0BCA Byte3=0x01)
                        //   (Real server sends 16b for 0x16 Byte3=0x01)
                        // ============================================================

                        if (byte3 == 0x00)
                        {
                            // Initial auth: 96-byte echo-back response
                            resp = Build96ByteResponse(buffer, n);
                            Log("AUTH_INIT", string.Format("{0} Initial auth response (96b) | Cmd=0x{1:X4} ServerType={2} Byte3=0x00", connTag, command, serverTypeId));
                        }
                        else
                        {
                            // Re-validation: 16-byte compact approval
                            resp = Build16ByteResponse(byte3);
                            Log("REVALID", string.Format("{0} Re-validation response (16b) | Cmd=0x{1:X4} Pkt#{2} Byte3=0x{3:X2}", connTag, command, packetCount, byte3));
                        }

                        try
                        {
                            stream.Write(resp, 0, resp.Length);
                            stream.Flush();

                            Interlocked.Increment(ref _totalPacketsOut);
                            Interlocked.Add(ref _totalBytesOut, resp.Length);
                            Interlocked.Increment(ref _approvedLicenses);

                            Log("APPROVED", string.Format("{0} License APPROVED | ServerType: {1} | Serial: {2} | In: {3}b Out: {4}b | MaxUsers: {5}",
                                connTag, serverTypeId, serial, n, resp.Length, MAX_USERS));

                            Log("SEND_HEX", string.Format("{0} Response: {1}", connTag, HexDump(resp, 0, Math.Min(resp.Length, 128))));

                            // Switch to persistent mode after first successful approval
                            if (!isApproved)
                            {
                                isApproved = true;
                                stream.ReadTimeout = System.Threading.Timeout.Infinite;
                                Log("PERSISTENT", string.Format("{0} Switched to PERSISTENT mode (ReadTimeout=Infinite) | ServerType: {1} — connection will stay alive for re-checks", connTag, serverTypeId));
                            }

                            lastActivity = DateTime.Now;
                        }
                        catch (IOException wex)
                        {
                            Interlocked.Increment(ref _totalErrors);
                            Log("WRITE_ERR", string.Format("{0} Failed to send response: {1}", connTag, wex.Message));
                            break;
                        }
                    }
                    else
                    {
                        // Non-C2 packet — send 16-byte fallback (same structure as approval)
                        string reason = n < 12
                            ? string.Format("Packet too small ({0} < 12 bytes)", n)
                            : string.Format("Invalid header 0x{0:X2} (expected 0xC2)", buffer[0]);

                        byte[] fallback = Build16ByteResponse((n >= 4) ? buffer[3] : (byte)0x00);

                        Log("FALLBACK", string.Format("{0} {1} | Sending 16-byte fallback response", connTag, reason));

                        try
                        {
                            stream.Write(fallback, 0, fallback.Length);
                            stream.Flush();
                            Interlocked.Increment(ref _totalPacketsOut);
                            Interlocked.Add(ref _totalBytesOut, fallback.Length);
                            Interlocked.Increment(ref _fallbackResponses);
                        }
                        catch (IOException wex)
                        {
                            Interlocked.Increment(ref _totalErrors);
                            Log("WRITE_ERR", string.Format("{0} Failed to send fallback: {1}", connTag, wex.Message));
                            break;
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _totalErrors);
            Log("ERROR", string.Format("{0} {1}: {2}", connTag, ex.GetType().Name, ex.Message));
        }
        finally
        {
            TimeSpan duration = DateTime.Now - connStart;
            Interlocked.Decrement(ref _activeConnections);
            Log("CLOSED", string.Format("{0} Connection closed | Duration: {1} | Packets: {2} | Active remaining: {3}",
                connTag, FormatDuration(duration), packetCount, _activeConnections));
            try { client.Close(); } catch { }
        }
    }

    // --- Logging Utilities ---

    private static void Log(string level, string message)
    {
        try
        {
            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            int threadId = Thread.CurrentThread.ManagedThreadId;
            string entry = string.Format("[{0}] [{1}] [T{2:D3}] {3}", timestamp, level.PadRight(10), threadId, message);

            string logFile = Path.Combine(LOG_DIR, "license_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");

            lock (_logLock)
            {
                File.AppendAllText(logFile, entry + Environment.NewLine);
            }
        }
        catch { }
    }

    private static string HexDump(byte[] data, int offset, int length)
    {
        if (data == null || length <= 0) return "(empty)";
        int end = Math.Min(offset + length, data.Length);
        StringBuilder sb = new StringBuilder((end - offset) * 3);
        for (int i = offset; i < end; i++)
        {
            if (i > offset) sb.Append(' ');
            sb.Append(data[i].ToString("X2"));
        }
        return sb.ToString();
    }

    private static string FormatDuration(TimeSpan ts)
    {
        if (ts.TotalDays >= 1)
            return string.Format("{0}d {1}h {2}m {3}s", (int)ts.TotalDays, ts.Hours, ts.Minutes, ts.Seconds);
        if (ts.TotalHours >= 1)
            return string.Format("{0}h {1}m {2}s", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
        if (ts.TotalMinutes >= 1)
            return string.Format("{0}m {1}s", (int)ts.TotalMinutes, ts.Seconds);
        return string.Format("{0}.{1:D3}s", ts.Seconds, ts.Milliseconds);
    }

    public static void Main(string[] args)
    {
        // Support --install and --uninstall for Windows Service management
        if (args.Length > 0)
        {
            string arg = args[0].ToLower().Trim();
            string exePath = System.Reflection.Assembly.GetExecutingAssembly().Location;

            if (arg == "--install" || arg == "-i")
            {
                Console.WriteLine("Installing MuDevsLicense service...");
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("sc.exe",
                        string.Format("create MuDevsLicense binPath= \"\\\"{0}\\\"\" start= auto DisplayName= \"MuDevs License Service\"", exePath));
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    var proc = System.Diagnostics.Process.Start(psi);
                    proc.WaitForExit();
                    Console.WriteLine(proc.StandardOutput.ReadToEnd());
                    Console.WriteLine(proc.StandardError.ReadToEnd());
                    Console.WriteLine("Service installed. Start with: sc start MuDevsLicense");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Install failed: " + ex.Message);
                }
                return;
            }
            else if (arg == "--uninstall" || arg == "-u")
            {
                Console.WriteLine("Uninstalling MuDevsLicense service...");
                try
                {
                    System.Diagnostics.Process.Start("sc.exe", "stop MuDevsLicense").WaitForExit();
                    System.Diagnostics.Process.Start("sc.exe", "delete MuDevsLicense").WaitForExit();
                    Console.WriteLine("Service uninstalled.");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Uninstall failed: " + ex.Message);
                }
                return;
            }
            else if (arg == "--console" || arg == "-c")
            {
                // Run in console mode for debugging
                Console.WriteLine("Running in CONSOLE mode (Ctrl+C to stop)...");
                var svc = new LicenseService();
                svc.OnStart(null);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; svc.OnStop(); };
                Thread.Sleep(System.Threading.Timeout.Infinite);
                return;
            }
            else if (arg == "--help" || arg == "-h")
            {
                Console.WriteLine("MuDevs License Service v2.0");
                Console.WriteLine("Usage:");
                Console.WriteLine("  --install   (-i)  Install as Windows Service");
                Console.WriteLine("  --uninstall (-u)  Uninstall Windows Service");
                Console.WriteLine("  --console   (-c)  Run in console mode (debug)");
                Console.WriteLine("  --help      (-h)  Show this help");
                Console.WriteLine("  (no args)         Run as Windows Service");
                return;
            }
        }

        ServiceBase.Run(new LicenseService());
    }
}
