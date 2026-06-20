using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Threading;

/// <summary>
/// MITM License Proxy Service v2.0
/// Sits between game servers and the real MuDevs license server.
/// Forwards all traffic, logs everything, saves binary captures.
/// Only logs auth connections (0x16, 0x0BCA) — ignores player/game traffic.
/// Install on the server WITH a real license to capture protocol behavior.
/// </summary>
public class LicenseProxyService : ServiceBase
{
    private TcpListener _listener;
    private Thread _listenerThread;
    private volatile bool _running;
    private static readonly string LOG_DIR = @"C:\logs";
    private static readonly string CAP_DIR = @"C:\logs\captures";
    private static readonly object _logLock = new object();

    private static long _totalConnections = 0;
    private static long _activeConnections = 0;
    private static long _totalPackets = 0;
    private static long _totalErrors = 0;
    private static long _proxyForwards = 0;
    private static long _authConnections = 0;
    private static long _ignoredConnections = 0;
    private Timer _heartbeatTimer;

    // Real license server - resolved at startup via DNS
    private static readonly string[] LICENSE_DOMAINS = { "l1.mudevs.com", "l2.mudevs.com", "l3.mudevs.com" };
    private static readonly string FALLBACK_IP = "94.23.120.48";
    private static string REAL_IP = null;
    private static readonly int REAL_PORT = 1235;
    private static readonly int LISTEN_PORT = 1235;

    // Known auth commands — only these are logged/captured in detail
    private const int CMD_AUTH = 0x16;
    private const int CMD_HEARTBEAT = 0x0BCA;

    public LicenseProxyService()
    {
        ServiceName = "MuDevsLicenseProxy";
        CanStop = true;
        CanPauseAndContinue = false;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        try { if (!Directory.Exists(LOG_DIR)) Directory.CreateDirectory(LOG_DIR); } catch { }
        try { if (!Directory.Exists(CAP_DIR)) Directory.CreateDirectory(CAP_DIR); } catch { }

        // Resolve real license server IP via external DNS (bypasses hosts file)
        foreach (string domain in LICENSE_DOMAINS)
        {
            string ip = ResolveDnsExternal(domain);
            if (ip != null && ip != "127.0.0.1")
            {
                REAL_IP = ip;
                Log("DNS", string.Format("Resolved {0} -> {1} (via 8.8.8.8)", domain, ip));
                break;
            }
        }
        if (REAL_IP == null)
        {
            REAL_IP = FALLBACK_IP;
            Log("DNS", string.Format("DNS failed, fallback: {0}", FALLBACK_IP));
        }

        Log("INFO", "========================================");
        Log("INFO", "  MuDevs License PROXY Service v2.0");
        Log("INFO", "  PID: " + System.Diagnostics.Process.GetCurrentProcess().Id);
        Log("INFO", "  Listen: 0.0.0.0:" + LISTEN_PORT);
        Log("INFO", "  Real Server: " + REAL_IP + ":" + REAL_PORT);
        Log("INFO", "  Log Dir: " + LOG_DIR);
        Log("INFO", "  Captures: " + CAP_DIR);
        Log("INFO", "  Mode: MITM PROXY (forward + log)");
        Log("INFO", "  Filter: Auth only (0x16, 0x0BCA)");
        Log("INFO", "========================================");

        _running = true;
        _listenerThread = new Thread(ListenerLoop);
        _listenerThread.IsBackground = true;
        _listenerThread.Start();

        _heartbeatTimer = new Timer(HeartbeatCallback, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));
        Log("INFO", "Service started. Waiting for game servers...");
    }

    protected override void OnStop()
    {
        Log("INFO", "========================================");
        Log("INFO", "  PROXY SERVICE STOPPING");
        Log("INFO", "  Conns: " + _totalConnections + " | Auth: " + _authConnections + " | Ignored: " + _ignoredConnections + " | Forwarded: " + _proxyForwards + " | Errors: " + _totalErrors);
        Log("INFO", "========================================");
        _running = false;
        if (_heartbeatTimer != null) { _heartbeatTimer.Dispose(); _heartbeatTimer = null; }
        try { if (_listener != null) _listener.Stop(); } catch { }
        if (_listenerThread != null) _listenerThread.Join(5000);
        Log("INFO", "Service stopped.");
    }

    private void HeartbeatCallback(object state)
    {
        Log("HEARTBEAT",
            string.Format("ALIVE | Conns: {0} (active: {1}) | Auth: {2} | Ignored: {3} | Forwarded: {4} | Errors: {5} | Threads: {6} | Mem: {7}MB",
                _totalConnections, _activeConnections, _authConnections, _ignoredConnections, _proxyForwards, _totalErrors,
                System.Diagnostics.Process.GetCurrentProcess().Threads.Count,
                GC.GetTotalMemory(false) / (1024 * 1024)));
    }

    private void ListenerLoop()
    {
        try
        {
            _listener = new TcpListener(IPAddress.Any, LISTEN_PORT);
            _listener.Start();
            Log("INFO", "TCP Listener started on 0.0.0.0:" + LISTEN_PORT);

            while (_running)
            {
                try
                {
                    if (!_listener.Pending()) { Thread.Sleep(100); continue; }

                    TcpClient client = _listener.AcceptTcpClient();
                    long connId = Interlocked.Increment(ref _totalConnections);
                    Interlocked.Increment(ref _activeConnections);

                    string ep = "unknown";
                    try { ep = client.Client.RemoteEndPoint.ToString(); } catch { }

                    Log("CONNECT", string.Format("#{0} from {1} (active: {2})", connId, ep, _activeConnections));

                    ThreadPool.QueueUserWorkItem(delegate { HandleClient(client, connId, ep); });
                }
                catch (SocketException sex)
                {
                    if (!_running) break;
                    Interlocked.Increment(ref _totalErrors);
                    Log("ERROR", "Listener: " + sex.Message);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _totalErrors);
                    Log("ERROR", "Listener: " + ex.GetType().Name + ": " + ex.Message);
                    Thread.Sleep(1000);
                }
            }
        }
        catch (Exception ex)
        {
            Log("FATAL", "ListenerLoop crashed: " + ex.Message);
        }
    }

    /// <summary>
    /// Check if a command is a known auth/license command (not player traffic).
    /// Auth commands: 0x16 (initial auth) and 0x0BCA (heartbeat/persistent validation).
    /// </summary>
    private static bool IsAuthCommand(int command)
    {
        return command == CMD_AUTH || command == CMD_HEARTBEAT;
    }

    private void HandleClient(TcpClient client, long connId, string remoteEP)
    {
        string tag = string.Format("#{0} [{1}]", connId, remoteEP);
        int pktCount = 0;
        DateTime connStart = DateTime.Now;
        TcpClient realConn = null;
        NetworkStream realStream = null;
        bool realOk = false;
        bool isAuthConn = false; // Will be determined from first packet
        bool classifiedConnection = false;

        try
        {
            // TCP KeepAlive on client
            try
            {
                byte[] ka = new byte[12];
                BitConverter.GetBytes((uint)1).CopyTo(ka, 0);
                BitConverter.GetBytes((uint)60000).CopyTo(ka, 4);
                BitConverter.GetBytes((uint)10000).CopyTo(ka, 8);
                client.Client.IOControl(IOControlCode.KeepAliveValues, ka, null);
            }
            catch { }

            // Connect to real license server
            try
            {
                realConn = new TcpClient();
                IAsyncResult ar = realConn.BeginConnect(REAL_IP, REAL_PORT, null, null);
                if (ar.AsyncWaitHandle.WaitOne(3000))
                {
                    realConn.EndConnect(ar);
                    realStream = realConn.GetStream();
                    realOk = true;
                    Log("PROXY", string.Format("{0} Connected to REAL {1}:{2}", tag, REAL_IP, REAL_PORT));

                    // KeepAlive on real connection too
                    try
                    {
                        byte[] ka2 = new byte[12];
                        BitConverter.GetBytes((uint)1).CopyTo(ka2, 0);
                        BitConverter.GetBytes((uint)60000).CopyTo(ka2, 4);
                        BitConverter.GetBytes((uint)10000).CopyTo(ka2, 8);
                        realConn.Client.IOControl(IOControlCode.KeepAliveValues, ka2, null);
                    }
                    catch { }
                }
                else
                {
                    Log("PROXY_ERR", string.Format("{0} REAL server timeout", tag));
                    try { realConn.Close(); } catch { }
                    realConn = null;
                }
            }
            catch (Exception pex)
            {
                Log("PROXY_ERR", string.Format("{0} REAL server error: {1}", tag, pex.Message));
                try { if (realConn != null) realConn.Close(); } catch { }
                realConn = null;
                realOk = false;
            }

            using (var stream = client.GetStream())
            {
                stream.ReadTimeout = 30000; // Initial timeout 30s
                byte[] buffer = new byte[8192];
                int lastCmd = 0;
                bool isFirstPacket = true;

                while (client.Connected)
                {
                    int n = 0;
                    try { n = stream.Read(buffer, 0, buffer.Length); }
                    catch (IOException ioex)
                    {
                        SocketException se = ioex.InnerException as SocketException;
                        bool isTimeout = (se != null && se.SocketErrorCode == SocketError.TimedOut);
                        if (isTimeout && pktCount == 0)
                            Log("TIMEOUT", string.Format("{0} Client never sent data (30s timeout)", tag));
                        else if (isAuthConn || !classifiedConnection)
                        {
                            Log("READ_ERR", string.Format("{0} {1}", tag, ioex.Message));
                            Interlocked.Increment(ref _totalErrors);
                        }
                        break;
                    }

                    if (n <= 0)
                    {
                        if (isAuthConn || !classifiedConnection)
                            Log("DISCONNECT", string.Format("{0} Client closed after {1} pkts", tag, pktCount));
                        break;
                    }

                    pktCount++;
                    Interlocked.Increment(ref _totalPackets);

                    // Parse C2 header to classify connection
                    int serverType = 0;
                    int cmd = 0;
                    string serial = "";

                    if (n >= 12 && buffer[0] == 0xC2)
                    {
                        int sz = (buffer[1] << 8) | buffer[2];
                        cmd = BitConverter.ToInt32(buffer, 4);
                        serverType = BitConverter.ToInt32(buffer, 8);

                        // Classify connection on first packet
                        if (!classifiedConnection)
                        {
                            classifiedConnection = true;
                            isAuthConn = IsAuthCommand(cmd);
                            if (isAuthConn)
                                Interlocked.Increment(ref _authConnections);
                            else
                                Interlocked.Increment(ref _ignoredConnections);
                        }

                        // Parse serial (offset 48, null-terminated ASCII) — only for auth
                        if (isAuthConn && n >= 84)
                        {
                            try
                            {
                                int sEnd = 48;
                                while (sEnd < n && buffer[sEnd] != 0x00 && sEnd < 48 + 36) sEnd++;
                                if (sEnd > 48)
                                    serial = Encoding.ASCII.GetString(buffer, 48, sEnd - 48);
                            }
                            catch { serial = "parse_err"; }
                        }

                        // Only log detail for auth connections
                        if (isAuthConn)
                        {
                            // Log incoming request (full hex for first 3 packets)
                            int hexLen = (pktCount <= 3) ? Math.Min(n, 256) : Math.Min(n, 128);
                            Log("C->S", string.Format("{0} Pkt#{1} | {2}b | {3}", tag, pktCount, n, HexDump(buffer, 0, hexLen)));

                            Log("PARSE", string.Format("{0} REQ Size={1} Cmd=0x{2:X8} ServerType={3} Byte3=0x{4:X2} Serial={5}",
                                tag, sz, cmd, serverType, buffer[3], serial));

                            // Detect command transitions
                            if (lastCmd != 0 && lastCmd != cmd)
                                Log("CMD_CHANGE", string.Format("{0} Command changed: 0x{1:X8} -> 0x{2:X8} at Pkt#{3}", tag, lastCmd, cmd, pktCount));

                            // First packet = initial auth
                            if (isFirstPacket)
                                Log("INIT_AUTH", string.Format("{0} === INITIAL AUTH === Cmd=0x{1:X8} ServerType={2} Serial={3}", tag, cmd, serverType, serial));
                        }

                        lastCmd = cmd;
                        isFirstPacket = false;
                    }
                    else if (!classifiedConnection)
                    {
                        // Non-C2 first packet — skip (likely not auth)
                        classifiedConnection = true;
                        isAuthConn = false;
                        Interlocked.Increment(ref _ignoredConnections);
                    }

                    // Skip detailed logging/capture for non-auth connections
                    // Still forward traffic transparently
                    if (isAuthConn && pktCount <= 5)
                        SaveCapture(string.Format("c{0}_p{1}_st{2}_cmd{3:X4}_req.bin", connId, pktCount, serverType, cmd), buffer, n);

                    byte[] resp = null;

                    // Forward to real server (always, regardless of auth or not)
                    if (realOk && realStream != null)
                    {
                        try
                        {
                            realStream.Write(buffer, 0, n);
                            realStream.Flush();

                            // Read real response
                            byte[] rbuf = new byte[8192];
                            realStream.ReadTimeout = 10000;
                            int rn = realStream.Read(rbuf, 0, rbuf.Length);
                            if (rn > 0)
                            {
                                resp = new byte[rn];
                                Array.Copy(rbuf, 0, resp, 0, rn);

                                // Only log response details for auth connections
                                if (isAuthConn)
                                {
                                    // Log response
                                    int rHexLen = (pktCount <= 3) ? Math.Min(rn, 256) : Math.Min(rn, 128);
                                    Log("S->C", string.Format("{0} REAL {1}b | {2}", tag, rn, HexDump(resp, 0, rHexLen)));

                                    // Parse response
                                    if (rn >= 8 && resp[0] == 0xC2)
                                    {
                                        int rSz = (resp[1] << 8) | resp[2];
                                        int rCmd = BitConverter.ToInt32(resp, 4);
                                        string parseLog = string.Format("{0} RESP Size={1} Cmd=0x{2:X8} Byte3=0x{3:X2}", tag, rSz, rCmd, resp[3]);
                                        if (rn >= 16)
                                        {
                                            int rStatus = BitConverter.ToInt32(resp, 12);
                                            parseLog += string.Format(" Status=0x{0:X8}", rStatus);
                                        }
                                        Log("PARSE", parseLog);

                                        // Log initial auth response details
                                        if (pktCount == 1)
                                            Log("INIT_RESP", string.Format("{0} === INITIAL AUTH RESPONSE === Size={1}b FullHex: {2}", tag, rn, HexDump(resp, 0, rn)));
                                    }

                                    // Log last 8 bytes
                                    if (rn >= 8)
                                    {
                                        uint dw1 = BitConverter.ToUInt32(resp, rn - 8);
                                        uint dw2 = BitConverter.ToUInt32(resp, rn - 4);
                                        Log("TAIL", string.Format("{0} Last8: {1} | DW1={2} (0x{3:X8}) DW2={4} (0x{5:X8})",
                                            tag, HexDump(resp, rn - 8, 8), dw1, dw1, dw2, dw2));
                                    }

                                    // Save response binary (first 5 packets)
                                    if (pktCount <= 5)
                                        SaveCapture(string.Format("c{0}_p{1}_st{2}_cmd{3:X4}_resp.bin", connId, pktCount, serverType, cmd), resp, rn);
                                }

                                Interlocked.Increment(ref _proxyForwards);

                                // After first successful exchange, switch to infinite timeout
                                if (pktCount == 1)
                                {
                                    stream.ReadTimeout = Timeout.Infinite;
                                    if (isAuthConn)
                                        Log("PERSISTENT", string.Format("{0} Switched to PERSISTENT mode (ReadTimeout=Infinite)", tag));
                                }
                            }
                            else
                            {
                                if (isAuthConn)
                                    Log("PROXY_ERR", string.Format("{0} REAL sent 0 bytes", tag));
                                realOk = false;
                            }
                        }
                        catch (Exception pex)
                        {
                            if (isAuthConn)
                                Log("PROXY_ERR", string.Format("{0} Forward error: {1}", tag, pex.Message));
                            realOk = false;
                        }
                    }

                    // Send response (real or nothing)
                    if (resp != null)
                    {
                        try
                        {
                            stream.Write(resp, 0, resp.Length);
                            stream.Flush();
                            if (isAuthConn)
                                Log("SENT", string.Format("{0} {1}b -> client", tag, resp.Length));
                        }
                        catch (IOException wex)
                        {
                            if (isAuthConn)
                                Log("WRITE_ERR", string.Format("{0} {1}", tag, wex.Message));
                            Interlocked.Increment(ref _totalErrors);
                            break;
                        }
                    }
                    else if (isAuthConn)
                    {
                        Log("NO_RESP", string.Format("{0} No response to send (real server failed)", tag));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref _totalErrors);
            if (isAuthConn || !classifiedConnection)
                Log("ERROR", string.Format("{0} {1}: {2}", tag, ex.GetType().Name, ex.Message));
        }
        finally
        {
            TimeSpan dur = DateTime.Now - connStart;
            Interlocked.Decrement(ref _activeConnections);
            if (isAuthConn || !classifiedConnection)
                Log("CLOSED", string.Format("{0} Duration={1} | Pkts={2} | Active={3} | Type={4}", tag, FormatDuration(dur), pktCount, _activeConnections, isAuthConn ? "AUTH" : "OTHER"));
            try { client.Close(); } catch { }
            try { if (realStream != null) realStream.Close(); } catch { }
            try { if (realConn != null) realConn.Close(); } catch { }
        }
    }

    // --- DNS Resolution (bypasses hosts file) ---

    private static string ResolveDnsExternal(string domain)
    {
        try
        {
            byte[] query;
            using (var ms = new MemoryStream())
            {
                ms.Write(new byte[] { 0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }, 0, 12);
                foreach (string label in domain.Split('.'))
                {
                    ms.WriteByte((byte)label.Length);
                    byte[] lb = Encoding.ASCII.GetBytes(label);
                    ms.Write(lb, 0, lb.Length);
                }
                ms.WriteByte(0);
                ms.Write(new byte[] { 0x00, 0x01, 0x00, 0x01 }, 0, 4);
                query = ms.ToArray();
            }

            using (var udp = new UdpClient())
            {
                udp.Client.ReceiveTimeout = 3000;
                udp.Send(query, query.Length, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 53));
                IPEndPoint ep = null;
                byte[] resp = udp.Receive(ref ep);

                int pos = 12;
                while (pos < resp.Length && resp[pos] != 0) { pos += resp[pos] + 1; }
                pos += 5;

                int anCount = (resp[6] << 8) | resp[7];
                for (int i = 0; i < anCount && pos < resp.Length - 10; i++)
                {
                    if ((resp[pos] & 0xC0) == 0xC0) pos += 2;
                    else { while (pos < resp.Length && resp[pos] != 0) { pos += resp[pos] + 1; } pos++; }

                    int rtype = (resp[pos] << 8) | resp[pos + 1];
                    int rdlen = (resp[pos + 8] << 8) | resp[pos + 9];
                    pos += 10;

                    if (rtype == 1 && rdlen == 4)
                        return string.Format("{0}.{1}.{2}.{3}", resp[pos], resp[pos + 1], resp[pos + 2], resp[pos + 3]);
                    pos += rdlen;
                }
            }
        }
        catch { }
        return null;
    }

    // --- Utilities ---

    private static void SaveCapture(string filename, byte[] data, int length)
    {
        try
        {
            byte[] copy = new byte[length];
            Array.Copy(data, 0, copy, 0, length);
            File.WriteAllBytes(Path.Combine(CAP_DIR, filename), copy);
        }
        catch { }
    }

    private static void Log(string level, string message)
    {
        try
        {
            string ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
            int tid = Thread.CurrentThread.ManagedThreadId;
            string entry = string.Format("[{0}] [{1}] [T{2:D3}] {3}", ts, level.PadRight(10), tid, message);
            string logFile = Path.Combine(LOG_DIR, "proxy_" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            lock (_logLock) { File.AppendAllText(logFile, entry + Environment.NewLine); }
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
        if (ts.TotalDays >= 1) return string.Format("{0}d {1}h {2}m", (int)ts.TotalDays, ts.Hours, ts.Minutes);
        if (ts.TotalHours >= 1) return string.Format("{0}h {1}m {2}s", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
        if (ts.TotalMinutes >= 1) return string.Format("{0}m {1}s", (int)ts.TotalMinutes, ts.Seconds);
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
                Console.WriteLine("Installing MuDevsLicenseProxy service...");
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("sc.exe",
                        string.Format("create MuDevsLicenseProxy binPath= \"\\\"{0}\\\"\" start= auto DisplayName= \"MuDevs License Proxy Service\"", exePath));
                    psi.UseShellExecute = false;
                    psi.RedirectStandardOutput = true;
                    psi.RedirectStandardError = true;
                    var proc = System.Diagnostics.Process.Start(psi);
                    proc.WaitForExit();
                    Console.WriteLine(proc.StandardOutput.ReadToEnd());
                    Console.WriteLine(proc.StandardError.ReadToEnd());
                    Console.WriteLine("Service installed. Start with: sc start MuDevsLicenseProxy");
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Install failed: " + ex.Message);
                }
                return;
            }
            else if (arg == "--uninstall" || arg == "-u")
            {
                Console.WriteLine("Uninstalling MuDevsLicenseProxy service...");
                try
                {
                    System.Diagnostics.Process.Start("sc.exe", "stop MuDevsLicenseProxy").WaitForExit();
                    System.Diagnostics.Process.Start("sc.exe", "delete MuDevsLicenseProxy").WaitForExit();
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
                Console.WriteLine("Running in CONSOLE mode (Ctrl+C to stop)...");
                var svc = new LicenseProxyService();
                svc.OnStart(null);
                Console.CancelKeyPress += (s, e) => { e.Cancel = true; svc.OnStop(); };
                Thread.Sleep(System.Threading.Timeout.Infinite);
                return;
            }
            else if (arg == "--help" || arg == "-h")
            {
                Console.WriteLine("MuDevs License Proxy Service v2.0");
                Console.WriteLine("Usage:");
                Console.WriteLine("  --install   (-i)  Install as Windows Service");
                Console.WriteLine("  --uninstall (-u)  Uninstall Windows Service");
                Console.WriteLine("  --console   (-c)  Run in console mode (debug)");
                Console.WriteLine("  --help      (-h)  Show this help");
                Console.WriteLine("  (no args)         Run as Windows Service");
                Console.WriteLine();
                Console.WriteLine("Filter: Only logs auth connections (0x16, 0x0BCA)");
                Console.WriteLine("        Player/game traffic is forwarded silently");
                return;
            }
        }

        ServiceBase.Run(new LicenseProxyService());
    }
}
