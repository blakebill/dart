#Requires -Version 7.0
<#
.SYNOPSIS
    Opt-in, strictly read-only lab performance and soak telemetry collector for Dart Network Control (Sections 5.2 & 5.3).

.DESCRIPTION
    Supports two lab modes on PowerShell 7+ (pwsh):
      - SoakTelemetry    : Periodically samples Dart (GUI) and fletch (kernel) process CPU, WorkingSet,
                           PrivateBytes, Handles, Threads, and optional read-only Clash API connection counts
                           over a 24-72h soak window, outputting CSV and a Markdown summary.
      - DataPlaneSummary : Generates an isolated LAN Section 5.2 benchmark trial template CSV (Direct vs
                           Standalone Fletch vs Dart-managed Fletch across TUN and SystemProxy) or summarizes
                           completed trial CSVs into Markdown tables without silently dropping failures.

    SAFETY GUARANTEES:
      - NEVER kills, stops, starts, or restarts Dart.exe, fletch.exe, or DartTunService.
      - NEVER reads from or writes to %APPDATA%\Dart\.

.EXAMPLE
    pwsh -NoProfile -File scripts\collect-lab-perf-soak.ps1 -Mode SoakTelemetry -DurationHours 24 -IntervalSeconds 30 -OutputDir C:\Temp\dart-soak

.EXAMPLE
    pwsh -NoProfile -File scripts\collect-lab-perf-soak.ps1 -Mode DataPlaneSummary -OutputDir C:\Temp\dart-dataplane
#>
param(
    [ValidateSet("SoakTelemetry", "DataPlaneSummary")]
    [string]$Mode = "SoakTelemetry",

    [string]$OutputDir = "",

    [double]$DurationHours = 24.0,

    [int]$IntervalSeconds = 30,

    [int]$MaxSamples = 0,

    [int]$ClashApiPort = 0,

    [string]$ClashApiSecret = "",

    [string]$EventTag = "steady",

    [string]$InputCsvPath = "",

    [switch]$Quiet
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

$Utf8NoBom = [System.Text.UTF8Encoding]::new($false)

function Write-Info {
    param(
        [string]$Message,
        [switch]$QuietMode
    )
    if (-not $QuietMode) {
        Write-Host $Message
    }
}

function Assert-SafeOutputDirectory {
    param([string]$TargetDir)

    if ([string]::IsNullOrWhiteSpace($TargetDir)) {
        throw "OutputDir must not be empty."
    }

    $fullTarget = [System.IO.Path]::GetFullPath($TargetDir).TrimEnd('\', '/')
    if (-not [string]::IsNullOrWhiteSpace($env:APPDATA)) {
        $dartAppData = [System.IO.Path]::GetFullPath((Join-Path $env:APPDATA "Dart")).TrimEnd('\', '/')
        $dartPrefix = $dartAppData + "\"
        if ($fullTarget.Equals($dartAppData, [System.StringComparison]::OrdinalIgnoreCase) -or
            $fullTarget.StartsWith($dartPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "Safety guard blocked OutputDir '$fullTarget': writing inside %APPDATA%\Dart is strictly forbidden."
        }
    }
    return $fullTarget
}

function ConvertTo-CsvField {
    param([object]$Value)
    if ($null -eq $Value) {
        return ""
    }
    $s = [string]$Value
    if ($s.IndexOfAny([char[]]@(',', '"', "`r", "`n")) -ge 0) {
        return '"' + $s.Replace('"', '""') + '"'
    }
    return $s
}

function Get-Percentile {
    param(
        [double[]]$Values,
        [double]$P
    )
    if ($null -eq $Values -or $Values.Length -eq 0) {
        return [double]::NaN
    }
    $copy = [double[]]::new($Values.Length)
    [System.Array]::Copy($Values, $copy, $Values.Length)
    [System.Array]::Sort($copy)
    if ($P -eq 0.5) {
        $idx = [int][Math]::Floor($copy.Length / 2.0)
    } else {
        $idx = [int][Math]::Ceiling($P * $copy.Length) - 1
    }
    if ($idx -lt 0) { $idx = 0 }
    if ($idx -ge $copy.Length) { $idx = $copy.Length - 1 }
    return $copy[$idx]
}

function Format-Metric {
    param(
        [double]$Val,
        [int]$Digits = 2
    )
    if ([double]::IsNaN($Val) -or [double]::IsInfinity($Val)) {
        return "N/A"
    }
    $fmt = "F" + $Digits.ToString([System.Globalization.CultureInfo]::InvariantCulture)
    return $Val.ToString($fmt, [System.Globalization.CultureInfo]::InvariantCulture)
}

function Get-HostEnvironmentObject {
    $osCaption = [System.Environment]::OSVersion.VersionString
    $cpuName = $env:PROCESSOR_IDENTIFIER
    try {
        $osInfo = Get-CimInstance -ClassName Win32_OperatingSystem -ErrorAction SilentlyContinue
        if ($null -ne $osInfo) {
            $osCaption = ("{0} (Build {1})" -f $osInfo.Caption, $osInfo.BuildNumber)
        }
        $cpuInfo = Get-CimInstance -ClassName Win32_Processor -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $cpuInfo -and -not [string]::IsNullOrWhiteSpace($cpuInfo.Name)) {
            $cpuName = $cpuInfo.Name.Trim()
        }
    } catch {
        # Best-effort read-only CIM lookup; fallback to .NET / env properties.
        Write-Verbose "CIM host query unavailable; using .NET fallback: $($_.Exception.Message)"
    }

    return [ordered]@{
        timestampUtc         = [DateTimeOffset]::UtcNow.ToString("O")
        mode                 = $Mode
        osVersion            = $osCaption
        powerShellVersion    = $PSVersionTable.PSVersion.ToString()
        cpuModel             = $cpuName
        logicalCores         = [Environment]::ProcessorCount
        processArchitecture  = $env:PROCESSOR_ARCHITECTURE
        safetyPolicy         = "ReadOnly_NoProcessControl_NoAppDataDartWrite"
    }
}

function Read-ClashApiConnectionsSnapshot {
    param(
        [int]$Port,
        [string]$Secret
    )

    if ($Port -le 0 -or $Port -gt 65535) {
        return [ordered]@{
            activeConns = ""
            downTotal   = ""
            upTotal     = ""
            apiError    = ""
        }
    }

    $headers = @{}
    if (-not [string]::IsNullOrWhiteSpace($Secret)) {
        $headers["Authorization"] = "Bearer " + $Secret.Trim()
    }
    $uri = "http://127.0.0.1:" + $Port.ToString([System.Globalization.CultureInfo]::InvariantCulture) + "/connections"
    try {
        $resp = Invoke-RestMethod -Uri $uri -Method Get -Headers $headers -TimeoutSec 2 -ErrorAction Stop
        $connCount = 0
        if ($null -ne $resp.connections) {
            $connCount = @($resp.connections).Count
        }
        $down = if ($null -ne $resp.downloadTotal) { [int64]$resp.downloadTotal } else { 0L }
        $up = if ($null -ne $resp.uploadTotal) { [int64]$resp.uploadTotal } else { 0L }
        return [ordered]@{
            activeConns = $connCount.ToString([System.Globalization.CultureInfo]::InvariantCulture)
            downTotal   = $down.ToString([System.Globalization.CultureInfo]::InvariantCulture)
            upTotal     = $up.ToString([System.Globalization.CultureInfo]::InvariantCulture)
            apiError    = ""
        }
    } catch {
        $msg = $_.Exception.Message
        if ([string]::IsNullOrWhiteSpace($msg)) {
            $msg = "ApiQueryFailed"
        }
        $msg = $msg.Replace("`r", " ").Replace("`n", " ")
        if ($msg.Length -gt 120) {
            $msg = $msg.Substring(0, 120)
        }
        return [ordered]@{
            activeConns = ""
            downTotal   = ""
            upTotal     = ""
            apiError    = $msg
        }
    }
}

function Invoke-SoakTelemetryMode {
    param(
        [string]$OutRoot,
        [double]$DurationHours,
        [int]$IntervalSeconds,
        [int]$MaxSamples,
        [int]$ClashApiPort,
        [string]$ClashApiSecret,
        [string]$EventTag,
        [switch]$Quiet
    )

    if ($IntervalSeconds -lt 1) {
        throw "IntervalSeconds must be >= 1."
    }
    if ($DurationHours -le 0 -and $MaxSamples -le 0) {
        throw "Specify positive DurationHours or positive MaxSamples."
    }

    $targetSamples = $MaxSamples
    if ($targetSamples -le 0) {
        $totalSec = [Math]::Max(1.0, $DurationHours * 3600.0)
        $targetSamples = [int][Math]::Ceiling($totalSec / $IntervalSeconds)
    }

    $envObj = Get-HostEnvironmentObject
    $envObj["durationHours"] = $DurationHours
    $envObj["intervalSeconds"] = $IntervalSeconds
    $envObj["targetSamples"] = $targetSamples
    $envObj["clashApiPortConfigured"] = $ClashApiPort
    $envObj["eventTag"] = $EventTag

    $envPath = Join-Path $OutRoot "soak-environment.json"
    [System.IO.File]::WriteAllText($envPath, ($envObj | ConvertTo-Json -Depth 4), $Utf8NoBom)

    $csvPath = Join-Path $OutRoot "soak-telemetry.csv"
    $header = "TimestampUtc,SampleIndex,ElapsedSec,EventTag,ProcessRole,ProcessName,Pid,CpuSec,CpuPctDelta," +
              "WorkingSetMB,PrivateBytesMB,PagedMemMB,Handles,Threads,ActiveConnections,DownloadTotalBytes,UploadTotalBytes,ApiError"
    [System.IO.File]::WriteAllText($csvPath, $header + "`r`n", $Utf8NoBom)

    $prevCpuByPid = @{}
    $roleSeries = @{
        "gui"    = [System.Collections.Generic.List[object]]::new()
        "kernel" = [System.Collections.Generic.List[object]]::new()
    }
    $targets = @(
        @{ Role = "gui"; Name = "Dart" },
        @{ Role = "kernel"; Name = "fletch" }
    )
    $logicalCores = [Math]::Max(1, [Environment]::ProcessorCount)
    $sw = [System.Diagnostics.Stopwatch]::StartNew()

    Write-Info ("Starting read-only soak telemetry: samples={0}, interval={1}s, out={2}" -f $targetSamples, $IntervalSeconds, $csvPath) -QuietMode:$Quiet

    for ($sample = 1; $sample -le $targetSamples; $sample++) {
        $nowUtc = [DateTimeOffset]::UtcNow.ToString("O")
        $elapsedSec = [Math]::Round($sw.Elapsed.TotalSeconds, 3)
        $apiSnap = Read-ClashApiConnectionsSnapshot -Port $ClashApiPort -Secret $ClashApiSecret
        $lines = [System.Collections.Generic.List[string]]::new()

        foreach ($t in $targets) {
            $role = $t.Role
            $procName = $t.Name
            $procs = @(Get-Process -Name $procName -ErrorAction SilentlyContinue)
            if ($procs.Count -eq 0) {
                $rowFields = @(
                    $nowUtc, $sample, $elapsedSec.ToString("F3", [System.Globalization.CultureInfo]::InvariantCulture),
                    $EventTag, $role, $procName, "0", "0.000", "0.00", "0.00", "0.00", "0.00", "0", "0",
                    $apiSnap.activeConns, $apiSnap.downTotal, $apiSnap.upTotal, $apiSnap.apiError
                )
                $escaped = @()
                foreach ($f in $rowFields) { $escaped += (ConvertTo-CsvField $f) }
                $lines.Add(($escaped -join ","))
                continue
            }

            foreach ($p in $procs) {
                $procId = 0
                $cpuSec = 0.0
                $wsMb = 0.0
                $privMb = 0.0
                $pagedMb = 0.0
                $handles = 0
                $threads = 0
                try {
                    $procId = $p.Id
                    $cpuSec = [double]$p.TotalProcessorTime.TotalSeconds
                    $wsMb = [double]$p.WorkingSet64 / 1048576.0
                    $privMb = [double]$p.PrivateMemorySize64 / 1048576.0
                    $pagedMb = [double]$p.PagedMemorySize64 / 1048576.0
                    $handles = [int]$p.HandleCount
                    $threads = [int]$p.Threads.Count
                } catch {
                    continue
                }

                $cpuPct = 0.0
                $pidKey = "{0}:{1}" -f $role, $procId
                if ($prevCpuByPid.ContainsKey($pidKey)) {
                    $prev = $prevCpuByPid[$pidKey]
                    $dt = $elapsedSec - $prev.ElapsedSec
                    $dCpu = $cpuSec - $prev.CpuSec
                    if ($dt -gt 0.01 -and $dCpu -ge 0.0) {
                        $cpuPct = ($dCpu / ($dt * $logicalCores)) * 100.0
                    }
                }
                $prevCpuByPid[$pidKey] = @{ CpuSec = $cpuSec; ElapsedSec = $elapsedSec }

                [void]$roleSeries[$role].Add([pscustomobject]@{
                    Sample       = $sample
                    CpuPct       = $cpuPct
                    WorkingSetMB = $wsMb
                    PrivateMB    = $privMb
                    Handles      = [double]$handles
                    Threads      = [double]$threads
                })

                $inv = [System.Globalization.CultureInfo]::InvariantCulture
                $rowFields = @(
                    $nowUtc, $sample, $elapsedSec.ToString("F3", $inv), $EventTag, $role, $procName,
                    $procId.ToString($inv), $cpuSec.ToString("F3", $inv), $cpuPct.ToString("F2", $inv),
                    $wsMb.ToString("F2", $inv), $privMb.ToString("F2", $inv), $pagedMb.ToString("F2", $inv),
                    $handles.ToString($inv), $threads.ToString($inv),
                    $apiSnap.activeConns, $apiSnap.downTotal, $apiSnap.upTotal, $apiSnap.apiError
                )
                $escaped = @()
                foreach ($f in $rowFields) { $escaped += (ConvertTo-CsvField $f) }
                $lines.Add(($escaped -join ","))
            }
        }

        if ($lines.Count -gt 0) {
            [System.IO.File]::AppendAllText($csvPath, (($lines -join "`r`n") + "`r`n"), $Utf8NoBom)
        }

        if ($sample -lt $targetSamples) {
            Start-Sleep -Seconds $IntervalSeconds
        }
    }

    $md = [System.Text.StringBuilder]::new()
    [void]$md.AppendLine("# Dart Section 5.3 Soak Telemetry Summary")
    [void]$md.AppendLine("")
    [void]$md.AppendLine(("- **OS**: {0}" -f $envObj.osVersion))
    [void]$md.AppendLine(("- **PowerShell**: {0} | **Logical Cores**: {1} | **Arch**: {2}" -f $envObj.powerShellVersion, $envObj.logicalCores, $envObj.processArchitecture))
    [void]$md.AppendLine(("- **Samples**: {0} | **Interval**: {1}s | **EventTag**: {2}" -f $targetSamples, $IntervalSeconds, $EventTag))
    [void]$md.AppendLine(("- **CSV Path**: ``{0}``" -f $csvPath))
    [void]$md.AppendLine("")
    [void]$md.AppendLine("| Role | Observed Samples | WorkingSet MB (Start / P50 / P95 / Max / End) | Private MB (Start / P50 / P95 / Max / End) | Handles (P50 / Max / End) | Threads (P50 / Max) | CPU % (P50 / P95 / Max) |")
    [void]$md.AppendLine("|---|---:|---|---|---|---|---|")

    foreach ($role in @("gui", "kernel")) {
        $items = @($roleSeries[$role])
        if ($items.Count -eq 0) {
            [void]$md.AppendLine(("| {0} | 0 | N/A (not running) | N/A | N/A | N/A | N/A |" -f $role))
            continue
        }
        $wsArr = [double[]]@($items | ForEach-Object { [double]$_.WorkingSetMB })
        $prArr = [double[]]@($items | ForEach-Object { [double]$_.PrivateMB })
        $hdArr = [double[]]@($items | ForEach-Object { [double]$_.Handles })
        $thArr = [double[]]@($items | ForEach-Object { [double]$_.Threads })
        $cpArr = [double[]]@($items | ForEach-Object { [double]$_.CpuPct })

        $wsText = "{0} / {1} / {2} / {3} / {4}" -f (Format-Metric $wsArr[0]), (Format-Metric (Get-Percentile $wsArr 0.5)), (Format-Metric (Get-Percentile $wsArr 0.95)), (Format-Metric (Get-Percentile $wsArr 1.0)), (Format-Metric $wsArr[$wsArr.Length - 1])
        $prText = "{0} / {1} / {2} / {3} / {4}" -f (Format-Metric $prArr[0]), (Format-Metric (Get-Percentile $prArr 0.5)), (Format-Metric (Get-Percentile $prArr 0.95)), (Format-Metric (Get-Percentile $prArr 1.0)), (Format-Metric $prArr[$prArr.Length - 1])
        $hdText = "{0} / {1} / {2}" -f (Format-Metric (Get-Percentile $hdArr 0.5) 0), (Format-Metric (Get-Percentile $hdArr 1.0) 0), (Format-Metric $hdArr[$hdArr.Length - 1] 0)
        $thText = "{0} / {1}" -f (Format-Metric (Get-Percentile $thArr 0.5) 0), (Format-Metric (Get-Percentile $thArr 1.0) 0)
        $cpText = "{0} / {1} / {2}" -f (Format-Metric (Get-Percentile $cpArr 0.5)), (Format-Metric (Get-Percentile $cpArr 0.95)), (Format-Metric (Get-Percentile $cpArr 1.0))

        [void]$md.AppendLine(("| {0} | {1} | {2} | {3} | {4} | {5} | {6} |" -f $role, $items.Count, $wsText, $prText, $hdText, $thText, $cpText))
    }

    $summaryPath = Join-Path $OutRoot "soak-summary.md"
    [System.IO.File]::WriteAllText($summaryPath, $md.ToString(), $Utf8NoBom)
    Write-Info ("Soak telemetry complete. Summary: {0}" -f $summaryPath) -QuietMode:$Quiet
}

function Invoke-DataPlaneSummaryMode {
    param(
        [string]$OutRoot,
        [string]$InputCsvPath,
        [switch]$Quiet
    )

    $envObj = Get-HostEnvironmentObject
    $envPath = Join-Path $OutRoot "dataplane-environment.json"
    [System.IO.File]::WriteAllText($envPath, ($envObj | ConvertTo-Json -Depth 4), $Utf8NoBom)

    if ([string]::IsNullOrWhiteSpace($InputCsvPath)) {
        $templatePath = Join-Path $OutRoot "dataplane-trials-template.csv"
        $header = "TrialId,Topology,ProxyMode,Scenario,Protocol,Mtu,Endpoint,DurationSec," +
                  "ThroughputDownMbps,ThroughputUpMbps,ConnectLatencyMs,TtfbMs,DnsQueryMs," +
                  "UdpLossPct,UdpJitterMs,FailureCount,TotalOps,DropoutMs,InterruptedConns," +
                  "KernelCpuPct,KernelMemMB,KernelHandles,GuiRespMs,Notes"
        $sb = [System.Text.StringBuilder]::new()
        [void]$sb.AppendLine($header)

        $matrix = @(
            @{ Topology = "Direct"; ProxyMode = "Direct"; Scenario = "TCP_SingleConn"; Protocol = "tcp"; Notes = "Isolated LAN direct baseline" },
            @{ Topology = "Direct"; ProxyMode = "Direct"; Scenario = "TCP_MultiConn"; Protocol = "tcp"; Notes = "Isolated LAN direct baseline (parallel streams)" },
            @{ Topology = "Direct"; ProxyMode = "Direct"; Scenario = "UDP_Sustained"; Protocol = "udp"; Notes = "Isolated LAN UDP direct baseline" },
            @{ Topology = "Direct"; ProxyMode = "Direct"; Scenario = "DNS_ColdCache"; Protocol = "dns"; Notes = "Cold resolver cache baseline" },
            @{ Topology = "Direct"; ProxyMode = "Direct"; Scenario = "DNS_WarmCache"; Protocol = "dns"; Notes = "Warm resolver cache baseline" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "SystemProxy"; Scenario = "TCP_SingleConn"; Protocol = "tcp"; Notes = "Proxy-aware client only" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "SystemProxy"; Scenario = "TCP_MultiConn"; Protocol = "tcp"; Notes = "Proxy-aware client only" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "TUN"; Scenario = "TCP_SingleConn"; Protocol = "tcp"; Notes = "Equivalent TUN config" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "TUN"; Scenario = "TCP_MultiConn"; Protocol = "tcp"; Notes = "Equivalent TUN config" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "TUN"; Scenario = "UDP_Sustained"; Protocol = "udp"; Notes = "UDP over TUN only" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "TUN"; Scenario = "DNS_ColdCache"; Protocol = "dns"; Notes = "TUN DNS cold cache" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "TUN"; Scenario = "DNS_WarmCache"; Protocol = "dns"; Notes = "TUN DNS warm cache" },
            @{ Topology = "StandaloneFletch"; ProxyMode = "TUN"; Scenario = "HighConnChurn"; Protocol = "tcp"; Notes = "High concurrency short-lived connections" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "SystemProxy"; Scenario = "TCP_SingleConn"; Protocol = "tcp"; Notes = "Proxy-aware client only" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "SystemProxy"; Scenario = "TCP_MultiConn"; Protocol = "tcp"; Notes = "Proxy-aware client only" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "TCP_SingleConn"; Protocol = "tcp"; Notes = "Equivalent TUN config under Dart GUI" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "TCP_MultiConn"; Protocol = "tcp"; Notes = "Equivalent TUN config under Dart GUI" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "UDP_Sustained"; Protocol = "udp"; Notes = "UDP over TUN under Dart GUI" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "DNS_ColdCache"; Protocol = "dns"; Notes = "TUN DNS cold cache under Dart GUI" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "DNS_WarmCache"; Protocol = "dns"; Notes = "TUN DNS warm cache under Dart GUI" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "HighConnChurn"; Protocol = "tcp"; Notes = "High concurrency churn under Dart GUI" },
            @{ Topology = "DartManagedFletch"; ProxyMode = "TUN"; Scenario = "ForwardingWithGuiRefreshAndReload"; Protocol = "tcp"; Notes = "Record throughput dip, dropoutMs, interruptedConns, guiRespMs" }
        )

        $trialIdx = 1
        foreach ($m in $matrix) {
            $id = "T" + $trialIdx.ToString("D3", [System.Globalization.CultureInfo]::InvariantCulture)
            $line = "{0},{1},{2},{3},{4},1500,lan-endpoint.local,30,,,,,,,,0,0,,,,,,,""{5}""" -f $id, $m.Topology, $m.ProxyMode, $m.Scenario, $m.Protocol, $m.Notes
            [void]$sb.AppendLine($line)
            $trialIdx++
        }

        [System.IO.File]::WriteAllText($templatePath, $sb.ToString(), $Utf8NoBom)
        Write-Info ("Generated Section 5.2 lab trial template: {0}" -f $templatePath) -QuietMode:$Quiet
        return
    }

    if (-not (Test-Path -LiteralPath $InputCsvPath)) {
        throw "InputCsvPath does not exist: $InputCsvPath"
    }

    $rows = @(Import-Csv -LiteralPath $InputCsvPath)
    if ($rows.Count -eq 0) {
        throw "InputCsvPath contains 0 rows: $InputCsvPath"
    }

    $groups = $rows | Group-Object -Property { "{0}|{1}|{2}" -f $_.Topology, $_.ProxyMode, $_.Scenario } | Sort-Object Name
    $md = [System.Text.StringBuilder]::new()
    [void]$md.AppendLine("# Dart Section 5.2 Isolated LAN Data-Plane Summary")
    [void]$md.AppendLine("")
    [void]$md.AppendLine(("- **Source CSV**: ``{0}`` ({1} total rows, 0 rows dropped)" -f (Resolve-Path -LiteralPath $InputCsvPath).Path, $rows.Count))
    [void]$md.AppendLine(("- **OS**: {0} | **PowerShell**: {1} | **Cores**: {2}" -f $envObj.osVersion, $envObj.powerShellVersion, $envObj.logicalCores))
    [void]$md.AppendLine("")
    [void]$md.AppendLine("| Topology | ProxyMode | Scenario | N | Failures (FailedOps/TotalOps) | Down Mbps P50/P95/[Min..Max] | TTFB ms P50/P95/P99 | DNS ms P50/P95 | UDP Loss% P95 | Kernel CPU% P95 / Mem MB P95 |")
    [void]$md.AppendLine("|---|---|---|---:|---|---|---|---|---|---|")

    foreach ($g in $groups) {
        $gRows = @($g.Group)
        $parts = $g.Name -split '\|'
        $topo = $parts[0]
        $pmode = $parts[1]
        $scen = $parts[2]

        $downList = [System.Collections.Generic.List[double]]::new()
        $ttfbList = [System.Collections.Generic.List[double]]::new()
        $dnsList = [System.Collections.Generic.List[double]]::new()
        $lossList = [System.Collections.Generic.List[double]]::new()
        $cpuList = [System.Collections.Generic.List[double]]::new()
        $memList = [System.Collections.Generic.List[double]]::new()

        $failOps = 0L
        $totalOps = 0L
        $failedRows = 0
        $inv = [System.Globalization.CultureInfo]::InvariantCulture
        $numStyle = [System.Globalization.NumberStyles]::Float

        foreach ($r in $gRows) {
            $tmp = 0.0
            $fCnt = 0L
            $tCnt = 0L
            if ([int64]::TryParse([string]$r.FailureCount, [ref]$fCnt)) { $failOps += $fCnt }
            if ([int64]::TryParse([string]$r.TotalOps, [ref]$tCnt)) { $totalOps += $tCnt }
            if ($fCnt -gt 0 -or $tCnt -le 0) { $failedRows++ }

            if ([double]::TryParse([string]$r.ThroughputDownMbps, $numStyle, $inv, [ref]$tmp)) { $downList.Add($tmp) }
            if ([double]::TryParse([string]$r.TtfbMs, $numStyle, $inv, [ref]$tmp)) { $ttfbList.Add($tmp) }
            if ([double]::TryParse([string]$r.DnsQueryMs, $numStyle, $inv, [ref]$tmp)) { $dnsList.Add($tmp) }
            if ([double]::TryParse([string]$r.UdpLossPct, $numStyle, $inv, [ref]$tmp)) { $lossList.Add($tmp) }
            if ([double]::TryParse([string]$r.KernelCpuPct, $numStyle, $inv, [ref]$tmp)) { $cpuList.Add($tmp) }
            if ([double]::TryParse([string]$r.KernelMemMB, $numStyle, $inv, [ref]$tmp)) { $memList.Add($tmp) }
        }

        $downArr = $downList.ToArray()
        $ttfbArr = $ttfbList.ToArray()
        $dnsArr = $dnsList.ToArray()
        $lossArr = $lossList.ToArray()
        $cpuArr = $cpuList.ToArray()
        $memArr = $memList.ToArray()

        $downTxt = if ($downArr.Length -gt 0) {
            "{0}/{1}/[{2}..{3}]" -f (Format-Metric (Get-Percentile $downArr 0.5)), (Format-Metric (Get-Percentile $downArr 0.95)), (Format-Metric (Get-Percentile $downArr 0.0)), (Format-Metric (Get-Percentile $downArr 1.0))
        } else { "N/A" }

        $ttfbP99 = if ($ttfbArr.Length -ge 20) { Format-Metric (Get-Percentile $ttfbArr 0.99) } else { "N/A(N<20)" }
        $ttfbTxt = if ($ttfbArr.Length -gt 0) {
            "{0}/{1}/{2}" -f (Format-Metric (Get-Percentile $ttfbArr 0.5)), (Format-Metric (Get-Percentile $ttfbArr 0.95)), $ttfbP99
        } else { "N/A" }

        $dnsTxt = if ($dnsArr.Length -gt 0) {
            "{0}/{1}" -f (Format-Metric (Get-Percentile $dnsArr 0.5)), (Format-Metric (Get-Percentile $dnsArr 0.95))
        } else { "N/A" }

        $lossTxt = if ($lossArr.Length -gt 0) { Format-Metric (Get-Percentile $lossArr 0.95) } else { "N/A" }
        $resTxt = "{0} / {1}" -f (Format-Metric (Get-Percentile $cpuArr 0.95)), (Format-Metric (Get-Percentile $memArr 0.95))
        $failTxt = "{0}/{1} rows ({2}/{3} ops)" -f $failedRows, $gRows.Count, $failOps, $totalOps

        [void]$md.AppendLine(("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} |" -f $topo, $pmode, $scen, $gRows.Count, $failTxt, $downTxt, $ttfbTxt, $dnsTxt, $lossTxt, $resTxt))
    }

    $summaryPath = Join-Path $OutRoot "dataplane-summary.md"
    [System.IO.File]::WriteAllText($summaryPath, $md.ToString(), $Utf8NoBom)
    Write-Info ("Summarized Section 5.2 lab data: {0}" -f $summaryPath) -QuietMode:$Quiet
}

if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path ([System.IO.Path]::GetTempPath()) ("dart-lab-" + $Mode.ToLowerInvariant() + "-" + [DateTimeOffset]::UtcNow.ToString("yyyyMMdd-HHmmss"))
}

$safeOut = Assert-SafeOutputDirectory -TargetDir $OutputDir
New-Item -ItemType Directory -Force -Path $safeOut | Out-Null

if ($Mode -eq "SoakTelemetry") {
    Invoke-SoakTelemetryMode `
        -OutRoot $safeOut `
        -DurationHours $DurationHours `
        -IntervalSeconds $IntervalSeconds `
        -MaxSamples $MaxSamples `
        -ClashApiPort $ClashApiPort `
        -ClashApiSecret $ClashApiSecret `
        -EventTag $EventTag `
        -Quiet:$Quiet
} else {
    Invoke-DataPlaneSummaryMode -OutRoot $safeOut -InputCsvPath $InputCsvPath -Quiet:$Quiet
}
