# ============================================================
# LICENSE PROXY - PERSISTENT BIDIRECTIONAL
# Captures ALL traffic between game servers and real license server.
#
# BEFORE RUNNING:
#   1. Stop MuDevsLicense service:  Stop-Service MuDevsLicense -Force
#   2. Make sure hosts file has:    127.0.0.1 l1.mudevs.com l2.mudevs.com l3.mudevs.com
#
# USAGE:
#   powershell -ExecutionPolicy Bypass -File license_proxy_persistent.ps1
# ============================================================

param(
    [string]$RealIP = "",
    [int]$ListenPort = 1235,
    [int]$RealPort = 1235
)

$ErrorActionPreference = "Continue"

# Resolve real IP from DNS (bypasses hosts file with -DnsOnly)
if ([string]::IsNullOrEmpty($RealIP)) {
    $domains = @("l1.mudevs.com", "l2.mudevs.com", "l3.mudevs.com")
    foreach ($d in $domains) {
        try {
            $r = Resolve-DnsName $d -Server 8.8.8.8 -Type A -DnsOnly -ErrorAction Stop |
                 Where-Object { $_.Type -eq 'A' -and $_.IPAddress -ne '127.0.0.1' } |
                 Select-Object -First 1
            if ($r) {
                $RealIP = $r.IPAddress
                Write-Host "[+] DNS: $d -> $RealIP (via 8.8.8.8)" -ForegroundColor Green
                break
            }
        } catch { Write-Host "[!] DNS failed for $d : $_" -ForegroundColor Yellow }
    }
    if ([string]::IsNullOrEmpty($RealIP)) {
        $RealIP = "94.23.120.48"
        Write-Host "[!] All DNS failed, fallback: $RealIP" -ForegroundColor Yellow
    }
}

$logDir = "C:\logs"
if (-not (Test-Path $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }

$logFile = Join-Path $logDir ("license_proxy_" + (Get-Date -Format "yyyy-MM-dd_HHmmss") + ".log")
$binDir = Join-Path $logDir "captures"
if (-not (Test-Path $binDir)) { New-Item -ItemType Directory -Path $binDir -Force | Out-Null }

function Write-Log {
    param([string]$Level, [string]$Message)
    $ts = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    $entry = "[$ts] [$($Level.PadRight(10))] $Message"
    $color = switch ($Level) {
        "CONNECT"   { "Green" }
        "C->S"      { "Magenta" }
        "S->C"      { "Cyan" }
        "PARSE"     { "Yellow" }
        "TAIL"      { "DarkYellow" }
        "CLOSED"    { "Red" }
        "ERROR"     { "Red" }
        "INFO"      { "White" }
        default     { "Gray" }
    }
    Write-Host $entry -ForegroundColor $color
    try { Add-Content -Path $logFile -Value $entry -ErrorAction SilentlyContinue } catch {}
}

function Format-HexBytes([byte[]]$Data, [int]$Max = 256) {
    if ($Data.Length -eq 0) { return "(empty)" }
    $len = [Math]::Min($Data.Length, $Max)
    return ($Data[0..($len-1)] | ForEach-Object { $_.ToString("X2") }) -join " "
}

# Check if port is free
$portCheck = Get-NetTCPConnection -LocalPort $ListenPort -ErrorAction SilentlyContinue
if ($portCheck) {
    $pids = $portCheck | Select-Object -ExpandProperty OwningProcess -Unique
    Write-Host ""
    Write-Host "[!] PORT $ListenPort IS IN USE by PID: $($pids -join ', ')" -ForegroundColor Red
    Write-Host "[!] Run: Stop-Service MuDevsLicense -Force" -ForegroundColor Red
    Write-Host "[!] Or:  taskkill /F /PID $($pids[0])" -ForegroundColor Red
    Write-Host ""
    Write-Host "Press ENTER to exit..." -ForegroundColor Yellow
    Read-Host
    exit 1
}

Write-Host ""
Write-Host "========================================" -ForegroundColor Green
Write-Host "  PERSISTENT LICENSE PROXY" -ForegroundColor Green
Write-Host "  Real Server : ${RealIP}:${RealPort}" -ForegroundColor Green
Write-Host "  Listen Port : 0.0.0.0:${ListenPort}" -ForegroundColor Green
Write-Host "  Log File    : $logFile" -ForegroundColor Green
Write-Host "  Captures    : $binDir" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
Write-Host ""

Write-Log "INFO" "Proxy starting | Real: ${RealIP}:${RealPort} | Listen: 0.0.0.0:${ListenPort}"

$listener = $null
try {
    $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Any, $ListenPort)
    $listener.Start()
    Write-Log "INFO" "Listener started on port $ListenPort. Waiting for game servers..."
} catch {
    Write-Host "[FATAL] Cannot bind to port ${ListenPort}: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Press ENTER to exit..." -ForegroundColor Yellow
    Read-Host
    exit 1
}

$connCount = 0

try {
    while ($true) {
        try {
            if (-not $listener.Pending()) {
                Start-Sleep -Milliseconds 100
                continue
            }
        } catch {
            Write-Log "ERROR" "Pending() failed: $($_.Exception.Message)"
            Start-Sleep -Seconds 1
            continue
        }

        $clientConn = $null
        try {
            $clientConn = $listener.AcceptTcpClient()
        } catch {
            Write-Log "ERROR" "AcceptTcpClient failed: $($_.Exception.Message)"
            continue
        }

        $connCount++
        $myConnId = $connCount
        $ep = "unknown"
        try { $ep = $clientConn.Client.RemoteEndPoint.ToString() } catch {}

        Write-Log "CONNECT" "#$myConnId from $ep"

        # Capture variables for the scriptblock closure
        $capturedClient = $clientConn
        $capturedRealIP = $RealIP
        $capturedRealPort = $RealPort
        $capturedConnId = $myConnId
        $capturedEP = $ep
        $capturedLogFile = $logFile
        $capturedBinDir = $binDir

        # Handle connection in background runspace
        $rs = [runspacefactory]::CreateRunspace()
        $rs.Open()
        $ps = [powershell]::Create()
        $ps.Runspace = $rs
        [void]$ps.AddScript({
            param($client, $rIP, $rPort, $cId, $cEP, $lf, $bd)

            function WL($lvl, $msg) {
                $e = "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff')] [$($lvl.PadRight(10))] [#$cId] $msg"
                try { [System.IO.File]::AppendAllText($lf, $e + "`r`n") } catch {}
            }
            function FH([byte[]]$d,[int]$m=256) {
                $l=[Math]::Min($d.Length,$m); ($d[0..($l-1)]|%{$_.ToString("X2")}) -join " "
            }

            $pktCount = 0
            $startTime = Get-Date
            $serverConn = $null

            try {
                $serverConn = New-Object System.Net.Sockets.TcpClient
                $serverConn.Connect($rIP, $rPort)
                WL "INFO" "Connected to real server ${rIP}:${rPort}"

                $cs = $client.GetStream()
                $ss = $serverConn.GetStream()

                # TCP KeepAlive
                try {
                    $ka = New-Object byte[] 12
                    [BitConverter]::GetBytes([uint32]1).CopyTo($ka, 0)
                    [BitConverter]::GetBytes([uint32]30000).CopyTo($ka, 4)
                    [BitConverter]::GetBytes([uint32]5000).CopyTo($ka, 8)
                    $client.Client.IOControl([System.Net.Sockets.IOControlCode]::KeepAliveValues, $ka, $null) | Out-Null
                    $serverConn.Client.IOControl([System.Net.Sockets.IOControlCode]::KeepAliveValues, $ka, $null) | Out-Null
                } catch {}

                $cbuf = New-Object byte[] 8192
                $sbuf = New-Object byte[] 8192

                while ($client.Connected -and $serverConn.Connected) {
                    $activity = $false

                    # Client -> Server
                    try {
                        if ($client.Client.Poll(50000, [System.Net.Sockets.SelectMode]::SelectRead)) {
                            if ($client.Client.Available -gt 0) {
                                $n = $cs.Read($cbuf, 0, $cbuf.Length)
                                if ($n -gt 0) {
                                    $pktCount++
                                    $data = [byte[]]($cbuf[0..($n-1)])
                                    $elapsed = ((Get-Date) - $startTime).ToString("hh\:mm\:ss")
                                    WL "C->S" "Pkt#$pktCount | $n bytes | T+$elapsed | $(FH $data)"

                                    $bf = [System.IO.Path]::Combine($bd, "c${cId}_p${pktCount}_c2s.bin")
                                    [System.IO.File]::WriteAllBytes($bf, $data)

                                    if ($n -ge 12 -and $data[0] -eq 0xC2) {
                                        $sz = ($data[1] -shl 8) -bor $data[2]
                                        $sub = $data[3]
                                        $cmd = [BitConverter]::ToInt32($data, 4)
                                        $stype = [BitConverter]::ToInt32($data, 8)
                                        WL "PARSE" "REQ Size=$sz Sub=0x$($sub.ToString('X2')) Cmd=0x$($cmd.ToString('X8')) ServerType=$stype"
                                    }

                                    $ss.Write($data, 0, $data.Length)
                                    $ss.Flush()
                                    $activity = $true
                                }
                            } else {
                                WL "CLOSED" "Client disconnected (0 bytes) | Pkts=$pktCount"
                                break
                            }
                        }
                    } catch {
                        WL "ERROR" "C->S error: $($_.Exception.Message)"
                        break
                    }

                    # Server -> Client
                    try {
                        if ($serverConn.Client.Poll(50000, [System.Net.Sockets.SelectMode]::SelectRead)) {
                            if ($serverConn.Client.Available -gt 0) {
                                $n = $ss.Read($sbuf, 0, $sbuf.Length)
                                if ($n -gt 0) {
                                    $pktCount++
                                    $data = [byte[]]($sbuf[0..($n-1)])
                                    $elapsed = ((Get-Date) - $startTime).ToString("hh\:mm\:ss")
                                    WL "S->C" "Pkt#$pktCount | $n bytes | T+$elapsed | $(FH $data)"

                                    $bf = [System.IO.Path]::Combine($bd, "c${cId}_p${pktCount}_s2c.bin")
                                    [System.IO.File]::WriteAllBytes($bf, $data)

                                    if ($n -ge 16 -and $data[0] -eq 0xC2) {
                                        $sz = ($data[1] -shl 8) -bor $data[2]
                                        $sub = $data[3]
                                        $cmd = [BitConverter]::ToInt32($data, 4)
                                        $status = [BitConverter]::ToInt32($data, 12)
                                        WL "PARSE" "RESP Size=$sz Sub=0x$($sub.ToString('X2')) Cmd=0x$($cmd.ToString('X8')) Status=0x$($status.ToString('X8'))"
                                    }
                                    if ($n -ge 8) {
                                        $tail = FH ([byte[]]($data[($n-8)..($n-1)]))
                                        $dw1 = [BitConverter]::ToUInt32($data, $n-8)
                                        $dw2 = [BitConverter]::ToUInt32($data, $n-4)
                                        WL "TAIL" "Last8=$tail | DWORD1=$dw1 (0x$($dw1.ToString('X8'))) DWORD2=$dw2 (0x$($dw2.ToString('X8')))"
                                    }

                                    $cs.Write($data, 0, $data.Length)
                                    $cs.Flush()
                                    $activity = $true
                                }
                            } else {
                                WL "CLOSED" "Real server disconnected | Pkts=$pktCount"
                                break
                            }
                        }
                    } catch {
                        WL "ERROR" "S->C error: $($_.Exception.Message)"
                        break
                    }

                    if (-not $activity) { Start-Sleep -Milliseconds 50 }
                }
            } catch {
                WL "ERROR" "Exception: $($_.Exception.Message)"
            } finally {
                $dur = ((Get-Date) - $startTime).ToString("d\.hh\:mm\:ss")
                WL "CLOSED" "Session ended | Duration=$dur | Pkts=$pktCount"
                try { $client.Close() } catch {}
                try { if ($serverConn) { $serverConn.Close() } } catch {}
            }
        }).AddArgument($capturedClient).AddArgument($capturedRealIP).AddArgument($capturedRealPort).AddArgument($capturedConnId).AddArgument($capturedEP).AddArgument($capturedLogFile).AddArgument($capturedBinDir)

        $ps.BeginInvoke() | Out-Null
        Write-Log "INFO" "#$myConnId handler started"
    }
} catch {
    Write-Log "ERROR" "Main loop: $($_.Exception.Message)"
    Write-Host "[ERROR] $($_.Exception.Message)" -ForegroundColor Red
} finally {
    if ($listener) { try { $listener.Stop() } catch {} }
    Write-Log "INFO" "Proxy stopped."
    Write-Host ""
    Write-Host "Proxy stopped. Press ENTER to close..." -ForegroundColor Yellow
    Read-Host
}
