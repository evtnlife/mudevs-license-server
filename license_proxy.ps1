# ============================================================
# HOW TO USE:
# 1. On the LICENSED machine, first get the real IP:
#      nslookup l1.mudevs.com
#    Write down the IP (e.g., 1.2.3.4)
#
# 2. Edit hosts file (as admin): 
#      notepad C:\Windows\System32\drivers\etc\hosts
#    Add this line:
#      127.0.0.1 l1.mudevs.com l2.mudevs.com l3.mudevs.com
#
# 3. Run this script with the REAL IP:
#      powershell -ExecutionPolicy Bypass -File license_proxy.ps1 -RealIP "186.235.193.29"
#
# 4. Start ConnectServer.exe
#
# 5. The proxy captures everything! Check license_real_capture.log
#
# 6. IMPORTANT: Remove the hosts entry after capturing!
# ============================================================

param(
    [string]$RealIP = "",
    [int]$ListenPort = 1235,
    [int]$RealPort = 1235
)

Write-Host "========================================" -ForegroundColor Green
Write-Host "  LICENSE PROXY / CAPTURE TOOL" -ForegroundColor Green
Write-Host "  Captures REAL license server response" -ForegroundColor Green
Write-Host "========================================" -ForegroundColor Green
Write-Host ""

if ([string]::IsNullOrEmpty($RealIP)) {
    Write-Host "[*] Resolvendo o IP real do servidor de licença (ignorando o arquivo hosts)..." -ForegroundColor Yellow
    try {
        $realIpObj = Resolve-DnsName l1.mudevs.com -Server 8.8.8.8 -Type A -ErrorAction Stop | Where-Object {$_.Type -eq 'A'} | Select-Object -First 1
        $RealIP = $realIpObj.IPAddress
        Write-Host "[+] IP real resolvido com sucesso: l1.mudevs.com -> $RealIP" -ForegroundColor Green
    } catch {
        Write-Host "[!] Não foi possível resolver l1.mudevs.com automaticamente. Verifique sua conexão com a internet." -ForegroundColor Red
        exit 1
    }
}

$logFile = ".\license_real_capture.log"
$responseFile = ".\license_real_response.bin"

function Log-Data {
    param([string]$Direction, [byte[]]$Data, [int]$ConnNum)
    
    $hexStr = ($Data | ForEach-Object { $_.ToString("X2") }) -join " "
    $timestamp = Get-Date -Format "yyyy-MM-dd HH:mm:ss.fff"
    
    $logEntry = "[$timestamp] Conn#$ConnNum $Direction ($($Data.Count) bytes): $hexStr"
    Write-Host $logEntry -ForegroundColor $(if ($Direction -eq "CLIENT->SERVER") { "Magenta" } else { "Green" })
    Add-Content -Path $logFile -Value $logEntry
    
    # Also log as ASCII where printable
    $ascii = ($Data | ForEach-Object {
        if ($_ -ge 0x20 -and $_ -le 0x7E) { [char]$_ } else { "." }
    }) -join ""
    $asciiEntry = "  ASCII: $ascii"
    Write-Host $asciiEntry -ForegroundColor DarkGray
    Add-Content -Path $logFile -Value $asciiEntry
}

Write-Host ""
Write-Host "[*] Real license server: ${RealIP}:${RealPort}" -ForegroundColor Yellow
Write-Host "[*] Listening on: 0.0.0.0:${ListenPort}" -ForegroundColor Yellow
Write-Host "[*] Log file: $logFile" -ForegroundColor Yellow
Write-Host "[*] Response dump: $responseFile" -ForegroundColor Yellow
Write-Host ""

$listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Any, $ListenPort)

try {
    $listener.Start()
    Write-Host "[*] PROXY READY! Start ConnectServer.exe now..." -ForegroundColor Green
    Write-Host ""
    
    $connCount = 0
    
    while ($true) {
        Write-Host "[*] Waiting for connection from ConnectServer..." -ForegroundColor Cyan
        $clientConn = $listener.AcceptTcpClient()
        $connCount++
        $clientEP = $clientConn.Client.RemoteEndPoint
        
        Write-Host ""
        Write-Host "============================================" -ForegroundColor Green
        Write-Host "[+] CONNECTION #$connCount from $clientEP" -ForegroundColor Green
        Write-Host "============================================" -ForegroundColor Green
        
        Add-Content -Path $logFile -Value "`n=== Connection #$connCount at $(Get-Date) ==="
        
        # Connect to real license server
        $serverConn = $null
        try {
            Write-Host "[*] Connecting to REAL server ${RealIP}:${RealPort}..." -ForegroundColor Yellow
            $serverConn = New-Object System.Net.Sockets.TcpClient
            $serverConn.Connect($RealIP, $RealPort)
            Write-Host "[+] Connected to real server!" -ForegroundColor Green
            
            $clientStream = $clientConn.GetStream()
            $serverStream = $serverConn.GetStream()
            
            $clientStream.ReadTimeout = 5000
            $serverStream.ReadTimeout = 5000
            
            $buffer = New-Object byte[] 8192
            $allServerResponses = @()
            
            # Read from client (ConnectServer sends auth request)
            try {
                $bytesRead = $clientStream.Read($buffer, 0, $buffer.Length)
                if ($bytesRead -gt 0) {
                    $clientData = $buffer[0..($bytesRead-1)]
                    Log-Data "CLIENT->SERVER" $clientData $connCount
                    
                    # Forward to real server
                    Write-Host "[>] Forwarding $bytesRead bytes to real server..." -ForegroundColor Yellow
                    $serverStream.Write($clientData, 0, $clientData.Count)
                    $serverStream.Flush()
                    
                    # Read response(s) from real server
                    Start-Sleep -Milliseconds 500  # Give server time to respond
                    
                    $responseRound = 0
                    while ($true) {
                        $responseRound++
                        try {
                            $serverStream.ReadTimeout = 3000
                            $bytesRead2 = $serverStream.Read($buffer, 0, $buffer.Length)
                            if ($bytesRead2 -gt 0) {
                                $serverData = $buffer[0..($bytesRead2-1)]
                                $allServerResponses += ,($serverData)
                                
                                Write-Host ""
                                Write-Host "!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!" -ForegroundColor Yellow
                                Write-Host "!!! REAL SERVER RESPONSE #$responseRound !!!" -ForegroundColor Yellow
                                Write-Host "!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!!" -ForegroundColor Yellow
                                Log-Data "SERVER->CLIENT" $serverData $connCount
                                
                                # Save response to binary file
                                $fileName = "license_real_response_${connCount}_${responseRound}.bin"
                                [System.IO.File]::WriteAllBytes(".\$fileName", [byte[]]$serverData)
                                Write-Host "[*] Response saved to: $fileName" -ForegroundColor Cyan
                                
                                # Forward response to client
                                Write-Host "[<] Forwarding response to ConnectServer..." -ForegroundColor Yellow
                                $clientStream.Write($serverData, 0, $serverData.Count)
                                $clientStream.Flush()
                                
                            } else {
                                Write-Host "[-] Real server sent 0 bytes" -ForegroundColor Red
                                break
                            }
                        } catch [System.IO.IOException] {
                            if ($responseRound -eq 1) {
                                Write-Host "[-] No response from real server (timeout)" -ForegroundColor Red
                            } else {
                                Write-Host "[*] No more data from server (got $($responseRound-1) response(s))" -ForegroundColor Gray
                            }
                            break
                        }
                    }
                    
                    # Continue reading any follow-up from client
                    try {
                        $clientStream.ReadTimeout = 3000
                        while ($true) {
                            $bytesRead3 = $clientStream.Read($buffer, 0, $buffer.Length)
                            if ($bytesRead3 -gt 0) {
                                $followUp = $buffer[0..($bytesRead3-1)]
                                Log-Data "CLIENT->SERVER (follow-up)" $followUp $connCount
                                
                                # Forward to server
                                $serverStream.Write($followUp, 0, $followUp.Count)
                                $serverStream.Flush()
                                
                                # Read server response
                                Start-Sleep -Milliseconds 300
                                try {
                                    $bytesRead4 = $serverStream.Read($buffer, 0, $buffer.Length)
                                    if ($bytesRead4 -gt 0) {
                                        $followResp = $buffer[0..($bytesRead4-1)]
                                        Log-Data "SERVER->CLIENT (follow-up)" $followResp $connCount
                                        $clientStream.Write($followResp, 0, $followResp.Count)
                                        $clientStream.Flush()
                                    }
                                } catch {}
                            } else { break }
                        }
                    } catch {}
                }
            } catch [System.IO.IOException] {
                Write-Host "[-] Client read error" -ForegroundColor Red
            }
            
        } catch {
            Write-Host "[!] Error connecting to real server: $_" -ForegroundColor Red
            Add-Content -Path $logFile -Value "[ERROR] Could not connect to real server: $_"
        } finally {
            if ($serverConn) { $serverConn.Close() }
            $clientConn.Close()
            Write-Host "[-] Connection #$connCount closed" -ForegroundColor Red
        }
        
        # Summary
        if ($allServerResponses.Count -gt 0) {
            Write-Host ""
            Write-Host "========================================" -ForegroundColor Green
            Write-Host "  CAPTURE SUMMARY - Connection #$connCount" -ForegroundColor Green
            Write-Host "========================================" -ForegroundColor Green
            foreach ($resp in $allServerResponses) {
                $hex = ($resp | ForEach-Object { $_.ToString("X2") }) -join " "
                Write-Host "  Response: $hex" -ForegroundColor Cyan
            }
            Write-Host ""
            Write-Host "  Check license_real_capture.log for details" -ForegroundColor Yellow
            Write-Host "  Binary files saved as license_real_response_*.bin" -ForegroundColor Yellow
            Write-Host "========================================" -ForegroundColor Green
        }
    }
} catch {
    Write-Host "[!] FATAL: $_" -ForegroundColor Red
} finally {
    $listener.Stop()
    Write-Host "[*] Proxy stopped." -ForegroundColor Yellow
}
