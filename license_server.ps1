# ============================================================
# MuDevs License Server Emulator
# Responds to all license check requests with a valid approval.
# Automatically configures the hosts file on first run.
#
# USAGE (run as Administrator):
#   powershell -ExecutionPolicy Bypass -File license_server.ps1
# ============================================================

param(
    [int]$ListenPort = 1235
)

# --- Log configuration ---
$LogDir = "C:\logs"
if (-not (Test-Path $LogDir)) {
    New-Item -Path $LogDir -ItemType Directory -Force | Out-Null
}

function Write-Log {
    param(
        [string]$Level,
        [string]$Message
    )
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    $logDate = Get-Date -Format "yyyy-MM-dd"
    $logFile = Join-Path $LogDir "license_ps_$logDate.log"
    $entry = "[$timestamp] [$($Level.PadRight(10))] $Message"
    
    # Write to file
    try {
        Add-Content -Path $logFile -Value $entry -ErrorAction Stop
    } catch {}
    
    # Also write to console
    $color = switch ($Level) {
        "ERROR"     { "Red" }
        "FATAL"     { "Red" }
        "WRITE_ERR" { "Red" }
        "READ_ERR"  { "Red" }
        "APPROVED"  { "Cyan" }
        "FALLBACK"  { "Yellow" }
        "HEARTBEAT" { "DarkGray" }
        "CONNECT"   { "Green" }
        "CLOSED"    { "DarkYellow" }
        "RECV"      { "Magenta" }
        "SEND"      { "Blue" }
        default     { "White" }
    }
    Write-Host $entry -ForegroundColor $color
}

function Get-HexDump {
    param([byte[]]$Data, [int]$MaxBytes = 64)
    if ($null -eq $Data -or $Data.Length -eq 0) { return "(empty)" }
    $len = [Math]::Min($Data.Length, $MaxBytes)
    return ($Data[0..($len-1)] | ForEach-Object { $_.ToString("X2") }) -join " "
}

# --- Hosts file auto-configuration ---
$hostsPath = "C:\Windows\System32\drivers\etc\hosts"
$hostsEntry = "127.0.0.1 l1.mudevs.com l2.mudevs.com l3.mudevs.com"

try {
    $hostsContent = Get-Content $hostsPath -Raw -ErrorAction Stop
    if ($hostsContent -notmatch "l1\.mudevs\.com") {
        Add-Content -Path $hostsPath -Value "`n$hostsEntry" -ErrorAction Stop
        Write-Log "INFO" "Hosts file updated: $hostsEntry"
    } else {
        Write-Log "INFO" "Hosts file already configured."
    }
} catch {
    Write-Log "ERROR" "Could not update hosts file (run as Administrator): $_"
    Write-Host "[!] Manually add this line to $hostsPath :" -ForegroundColor Yellow
    Write-Host "    $hostsEntry" -ForegroundColor Cyan
}

# --- Captured real license response (96 bytes from 94.23.120.48) ---
[byte[]]$LICENSE_RESPONSE = @(
    0xC2, 0x00, 0x60, 0x00, 0x16, 0x00, 0x00, 0x00,
    0x04, 0x00, 0x00, 0x00, 0x05, 0x00, 0x00, 0x00,
    0x04, 0x00, 0x00, 0x00, 0x36, 0x30, 0x39, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x00, 0x00, 0x00, 0x00, 0x41, 0x41, 0x32, 0x32,
    0x41, 0x31, 0x43, 0x36, 0x2D, 0x30, 0x36, 0x43,
    0x43, 0x42, 0x33, 0x32, 0x30, 0x2D, 0x30, 0x31,
    0x41, 0x33, 0x35, 0x39, 0x31, 0x32, 0x2D, 0x33,
    0x31, 0x42, 0x33, 0x31, 0x44, 0x46, 0x46, 0x00,
    0x0F, 0x27, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
)

# --- Counters ---
$script:totalConnections = 0
$script:activeConnections = 0
$script:approvedLicenses = 0
$script:fallbackResponses = 0
$script:totalErrors = 0

Write-Log "INFO" "========================================"
Write-Log "INFO" "  MuDevs LICENSE SERVER (PowerShell)"
Write-Log "INFO" "  PID: $PID"
Write-Log "INFO" "  Port: $ListenPort | Response: $($LICENSE_RESPONSE.Length) bytes"
Write-Log "INFO" "  Log Dir: $LogDir"
Write-Log "INFO" "========================================"

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Any, $ListenPort)

try {
    $listener.Start()
    Write-Log "INFO" "TCP Listener started on 0.0.0.0:$ListenPort"

    # Heartbeat tracking
    $lastHeartbeat = Get-Date

    while ($true) {
        # Periodic heartbeat log every 5 minutes
        $now = Get-Date
        if (($now - $lastHeartbeat).TotalMinutes -ge 5) {
            Write-Log "HEARTBEAT" "ALIVE | Conns: $($script:totalConnections) (active: $($script:activeConnections)) | Approved: $($script:approvedLicenses) | Fallback: $($script:fallbackResponses) | Errors: $($script:totalErrors)"
            $lastHeartbeat = $now
        }

        # Non-blocking check for pending connections
        if (-not $listener.Pending()) {
            Start-Sleep -Milliseconds 200
            continue
        }

        $client = $listener.AcceptTcpClient()
        $script:totalConnections++
        $script:activeConnections++
        $connId = $script:totalConnections
        $connStart = Get-Date

        $ep = "unknown"
        try { $ep = $client.Client.RemoteEndPoint.ToString() } catch {}
        $connTag = "#$connId [$ep]"

        Write-Log "CONNECT" "$connTag New connection (active: $($script:activeConnections))"

        $packetCount = 0

        try {
            $stream = $client.GetStream()
            $stream.ReadTimeout = 10000
            $buffer = New-Object byte[] 8192

            Write-Log "STREAM" "$connTag Stream opened | ReadTimeout: $($stream.ReadTimeout)ms"

            while ($client.Connected) {
                $n = 0
                try {
                    $n = $stream.Read($buffer, 0, $buffer.Length)
                } catch {
                    $script:totalErrors++
                    Write-Log "READ_ERR" "$connTag Read failed after $packetCount packets: $_"
                    break
                }

                if ($n -le 0) {
                    Write-Log "DISCONNECT" "$connTag Client sent 0 bytes (graceful close) after $packetCount packets"
                    break
                }

                $packetCount++

                # Log incoming packet
                $hexHeader = Get-HexDump -Data $buffer[0..([Math]::Min($n, 32)-1)]
                Write-Log "RECV" "$connTag Packet #$packetCount | $n bytes | Header: $hexHeader"

                # Full hex dump
                if ($n -le 256) {
                    $hexFull = Get-HexDump -Data $buffer[0..($n-1)] -MaxBytes $n
                    Write-Log "RECV_HEX" "$connTag Full data: $hexFull"
                }

                if ($n -ge 12 -and $buffer[0] -eq 0xC2) {
                    # Parse request
                    $reqSize = ($buffer[1] -shl 8) -bor $buffer[2]
                    $command = [BitConverter]::ToInt32($buffer, 4)
                    $serverTypeId = [BitConverter]::ToInt32($buffer, 8)
                    
                    # Extract serial
                    $serial = "N/A"
                    if ($n -gt 12) {
                        try {
                            $serialEnd = 12
                            while ($serialEnd -lt $n -and $buffer[$serialEnd] -ne 0x00) { $serialEnd++ }
                            if ($serialEnd -gt 12) {
                                $serial = [System.Text.Encoding]::ASCII.GetString($buffer, 12, $serialEnd - 12)
                            }
                        } catch { $serial = "parse_error" }
                    }

                    Write-Log "REQUEST" "$connTag C2 Packet | ReqSize: $reqSize | Command: 0x$($command.ToString('X8')) | ServerTypeID: $serverTypeId | Serial: $serial"

                    # Build response
                    $newSize = $n + 12
                    $resp = New-Object byte[] $newSize
                    
                    # Copy first 12 bytes exactly (Header + Command + ServerTypeID)
                    [Array]::Copy($buffer, 0, $resp, 0, 12)
                    
                    # Update the packet size in the header
                    $resp[1] = [byte]($newSize -shr 8)
                    $resp[2] = [byte]($newSize -band 0xFF)
                    
                    # Insert Approve Status (0x05) at index 12
                    $resp[12] = 0x05; $resp[13] = 0x00; $resp[14] = 0x00; $resp[15] = 0x00
                    
                    # Copy the rest of the client payload, shifted by 4 bytes
                    $remainingBytes = $n - 12
                    [Array]::Copy($buffer, 12, $resp, 16, $remainingBytes)
                    
                    # Append Max Users / Extra validation suffix at the very end (0x270F = 9999)
                    $resp[$newSize - 8] = 0x0F
                    $resp[$newSize - 7] = 0x27
                    $resp[$newSize - 6] = 0x00
                    $resp[$newSize - 5] = 0x00
                    $resp[$newSize - 4] = 0x00
                    $resp[$newSize - 3] = 0x00
                    $resp[$newSize - 2] = 0x00
                    $resp[$newSize - 1] = 0x00

                    try {
                        $stream.Write($resp, 0, $resp.Length)
                        $stream.Flush()
                        $script:approvedLicenses++

                        Write-Log "APPROVED" "$connTag License APPROVED | ServerType: $serverTypeId | Serial: $serial | In: ${n}b Out: $($resp.Length)b | MaxUsers: 9999"

                        # Log response hex
                        $respHex = Get-HexDump -Data $resp -MaxBytes 128
                        Write-Log "SEND_HEX" "$connTag Response: $respHex"
                    } catch {
                        $script:totalErrors++
                        Write-Log "WRITE_ERR" "$connTag Failed to send APPROVED response: $_"
                        break
                    }
                } else {
                    # Fallback
                    $reason = if ($n -lt 12) { "Packet too small ($n < 12 bytes)" } else { "Invalid header byte 0x$($buffer[0].ToString('X2')) (expected 0xC2)" }
                    Write-Log "FALLBACK" "$connTag $reason | Sending static LICENSE_RESPONSE ($($LICENSE_RESPONSE.Length) bytes)"

                    try {
                        $stream.Write($LICENSE_RESPONSE, 0, $LICENSE_RESPONSE.Length)
                        $stream.Flush()
                        $script:fallbackResponses++
                        Write-Log "SEND" "$connTag Static response sent ($($LICENSE_RESPONSE.Length) bytes)"
                    } catch {
                        $script:totalErrors++
                        Write-Log "WRITE_ERR" "$connTag Failed to send FALLBACK response: $_"
                        break
                    }
                }
            }
        } catch {
            $script:totalErrors++
            Write-Log "ERROR" "$connTag Unhandled exception: $_"
            Write-Log "ERROR" "$connTag StackTrace: $($_.ScriptStackTrace)"
        } finally {
            $duration = (Get-Date) - $connStart
            $script:activeConnections--
            $durationStr = if ($duration.TotalHours -ge 1) { "$([int]$duration.TotalHours)h $($duration.Minutes)m $($duration.Seconds)s" }
                           elseif ($duration.TotalMinutes -ge 1) { "$([int]$duration.TotalMinutes)m $($duration.Seconds)s" }
                           else { "$($duration.Seconds).$($duration.Milliseconds.ToString('D3'))s" }

            Write-Log "CLOSED" "$connTag Connection closed | Duration: $durationStr | Packets: $packetCount | Active remaining: $($script:activeConnections)"
            $client.Close()
        }
    }
} catch {
    $script:totalErrors++
    Write-Log "FATAL" "License server crashed: $_"
    Write-Log "FATAL" "StackTrace: $($_.ScriptStackTrace)"
} finally {
    $listener.Stop()
    Write-Log "INFO" "License server stopped."
}
