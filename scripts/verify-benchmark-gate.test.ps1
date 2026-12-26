# Copyright (c) Erickson Lopez. MIT License.
# Unit tests for verify-benchmark-gate.ps1

$ErrorActionPreference = "Stop"

$scriptPath = Join-Path $PSScriptRoot "verify-benchmark-gate.ps1"
$testTempDir = Join-Path $PSScriptRoot "temp-bench-test"

if (Test-Path $testTempDir) { Remove-Item -Path $testTempDir -Recurse -Force }
New-Item -ItemType Directory -Path (Join-Path $testTempDir "reports") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $testTempDir "baseline") -Force | Out-Null

$reportsDir = Join-Path $testTempDir "reports"
$baselineDir = Join-Path $testTempDir "baseline"
$baselineFile = Join-Path $baselineDir "baseline.json"

function Run-Gate($repDir, $baseFile, [double]$threshold = 5.0, [switch]$failOnMissing) {
    $pinfo = New-Object System.Diagnostics.ProcessStartInfo
    $pinfo.FileName = "powershell.exe"
    $failFlag = if ($failOnMissing) { " -FailOnMissingReports" } else { "" }
    $pinfo.Arguments = "-ExecutionPolicy Bypass -File `"$scriptPath`" -ReportDir `"$repDir`" -BaselinePath `"$baseFile`" -MaxLatencyRegressionPercent $threshold$failFlag"
    $pinfo.RedirectStandardOutput = $true
    $pinfo.RedirectStandardError = $true
    $pinfo.UseShellExecute = $false

    $p = New-Object System.Diagnostics.Process
    $p.StartInfo = $pinfo
    $p.Start() | Out-Null
    $stdout = $p.StandardOutput.ReadToEnd()
    $stderr = $p.StandardError.ReadToEnd()
    $p.WaitForExit()
    return [PSCustomObject]@{
        ExitCode = $p.ExitCode
        Stdout   = $stdout
        Stderr   = $stderr
    }
}

try {
    Write-Host "Running tests for verify-benchmark-gate.ps1...`n" -ForegroundColor Cyan

    # Test 1: No reports found (should exit 0 with warning unless -FailOnMissingReports is set)
    $emptyDir = Join-Path $testTempDir "empty"
    New-Item -ItemType Directory -Path $emptyDir -Force | Out-Null
    $res1 = Run-Gate $emptyDir $baselineFile
    if ($res1.ExitCode -eq 0 -and $res1.Stdout -match "No BenchmarkDotNet JSON reports") {
        Write-Host "PASS Test 1: Missing reports directory exits 0 with warning." -ForegroundColor Green
    } else {
        throw "FAIL Test 1: Expected exit 0 with warning, got exit $($res1.ExitCode). Stdout: $($res1.Stdout) Stderr: $($res1.Stderr)"
    }

    # Test 1b: No reports found with -FailOnMissingReports (must exit 1)
    $res1b = Run-Gate $emptyDir $baselineFile -failOnMissing
    if ($res1b.ExitCode -eq 1 -and $res1b.Stdout -match "No BenchmarkDotNet JSON reports") {
        Write-Host "PASS Test 1b: Missing reports with -FailOnMissingReports exits 1." -ForegroundColor Green
    } else {
        throw "FAIL Test 1b: Expected exit 1 with -FailOnMissingReports, got exit $($res1b.ExitCode). Stdout: $($res1b.Stdout) Stderr: $($res1b.Stderr)"
    }

    # Test 2: Clean 0B and within baseline
    $baselineData = @{
        Benchmarks = @{
            "GenerateAuditId" = @{ MeanNs = 10.0; AllocatedBytes = 0; ZeroAlloc = $true }
            "ComputeHash"     = @{ MeanNs = 100.0; AllocatedBytes = 152; ZeroAlloc = $false }
            "AppendSingle"    = @{ MeanNs = 20.0; AllocatedBytes = 16; ZeroAlloc = $false }
        }
    } | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText($baselineFile, $baselineData, [System.Text.UTF8Encoding]::new($false))

    $reportData = @{
        Title = "CleanReport"
        Benchmarks = @(
            @{
                Method = "GenerateAuditId"
                Statistics = @{ Mean = 10.2 } # +2% (<= 5%)
                Memory = @{ BytesAllocatedPerOperation = 0 }
            },
            @{
                Method = "ComputeHash"
                Statistics = @{ Mean = 98.0 } # -2%
                Memory = @{ BytesAllocatedPerOperation = 152 }
            },
            @{
                Method = "AppendSingle"
                Statistics = @{ Mean = 20.6 } # +3%
                Memory = @{ BytesAllocatedPerOperation = 16 }
            }
        )
    } | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText((Join-Path $reportsDir "BenchmarkRun-clean-report.json"), $reportData, [System.Text.UTF8Encoding]::new($false))

    $res2 = Run-Gate $reportsDir $baselineFile
    if ($res2.ExitCode -eq 0 -and $res2.Stdout -match "BENCHMARK GATE PASSED") {
        Write-Host "PASS Test 2: Clean 0B and valid latency passes gate." -ForegroundColor Green
    } else {
        throw "FAIL Test 2: Expected pass, got exit $($res2.ExitCode). Stdout: $($res2.Stdout) Stderr: $($res2.Stderr)"
    }

    # Test 3: Zero-Allocation violation (AllocatedBytes > 0 on GenerateAuditId hot path)
    $badAllocReport = @{
        Title = "BadAllocReport"
        Benchmarks = @(
            @{
                Method = "GenerateAuditId"
                Statistics = @{ Mean = 10.0 }
                Memory = @{ BytesAllocatedPerOperation = 24 } # VIOLATION!
            }
        )
    } | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText((Join-Path $reportsDir "BenchmarkRun-clean-report.json"), $badAllocReport, [System.Text.UTF8Encoding]::new($false))

    $res3 = Run-Gate $reportsDir $baselineFile
    if ($res3.ExitCode -eq 1 -and $res3.Stdout -match "Zero-allocation invariant VIOLATED") {
        Write-Host "PASS Test 3: Hot-path allocation (> 0 B) triggers gate failure." -ForegroundColor Green
    } else {
        throw "FAIL Test 3: Expected failure on allocation > 0, got exit $($res3.ExitCode). Stdout: $($res3.Stdout) Stderr: $($res3.Stderr)"
    }

    # Test 4: Latency regression violation (> 5% slower than baseline)
    $badLatencyReport = @{
        Title = "BadLatencyReport"
        Benchmarks = @(
            @{
                Method = "AppendSingle"
                Statistics = @{ Mean = 23.0 } # +15% vs baseline 20.0 (threshold 5%)
                Memory = @{ BytesAllocatedPerOperation = 16 }
            }
        )
    } | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText((Join-Path $reportsDir "BenchmarkRun-clean-report.json"), $badLatencyReport, [System.Text.UTF8Encoding]::new($false))

    $res4 = Run-Gate $reportsDir $baselineFile -threshold 5.0
    if ($res4.ExitCode -eq 1 -and $res4.Stdout -match "Latency regressed") {
        Write-Host "PASS Test 4: Latency regression (+15% > +5%) triggers gate failure." -ForegroundColor Green
    } else {
        throw "FAIL Test 4: Expected failure on latency regression, got exit $($res4.ExitCode). Stdout: $($res4.Stdout) Stderr: $($res4.Stderr)"
    }

    # Test 5: Baseline-declared ZeroAlloc method violation
    $domainBaseline = @{
        Benchmarks = @{
            "CustomCrypto_Hash" = @{ MeanNs = 100.0; AllocatedBytes = 0; ZeroAlloc = $true }
        }
    } | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText($baselineFile, $domainBaseline, [System.Text.UTF8Encoding]::new($false))

    $domainReport = @{
        Title = "DomainReport"
        Benchmarks = @(
            @{
                Method = "CustomCrypto_Hash"
                Statistics = @{ Mean = 100.0 }
                Memory = @{ BytesAllocatedPerOperation = 16 } # VIOLATION!
            }
        )
    } | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText((Join-Path $reportsDir "BenchmarkRun-clean-report.json"), $domainReport, [System.Text.UTF8Encoding]::new($false))

    $res5 = Run-Gate $reportsDir $baselineFile
    if ($res5.ExitCode -eq 1 -and $res5.Stdout -match "Zero-allocation invariant VIOLATED: Method 'CustomCrypto_Hash'") {
        Write-Host "PASS Test 5: Baseline-declared zero-alloc method triggers failure when allocating > 0 B." -ForegroundColor Green
    } else {
        throw "FAIL Test 5: Expected failure for CustomCrypto_Hash, got exit $($res5.ExitCode). Stdout: $($res5.Stdout) Stderr: $($res5.Stderr)"
    }

    Write-Host "`nAll verify-benchmark-gate tests passed successfully!" -ForegroundColor Green
}
finally {
    if (Test-Path $testTempDir) { Remove-Item -Path $testTempDir -Recurse -Force }
}
