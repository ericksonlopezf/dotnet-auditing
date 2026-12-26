# Copyright (c) Erickson Lopez. MIT License.
<#
.SYNOPSIS
    Runs Stryker.NET mutation testing locally across all or selected ecosystem packages.
.DESCRIPTION
    Executes Stryker from tests/ directory to avoid .slnx solution-context collisions in dotnet-stryker 5.2.0.
.PARAMETER Package
    Target package to mutate (default: "All"). Accepts any package key or "All".
.PARAMETER MutationLevel
    Mutation level to run (Basic, Standard, Advanced). Default is Standard.
#>

[CmdletBinding()]
param (
    [string]$Package = "All",
    [ValidateSet("Basic", "Standard", "Advanced")]
    [string]$MutationLevel = "Standard"
)

$ErrorActionPreference = "Stop"

$packages = [ordered]@{
    "Core"                = @{ config = "stryker-config.json"; output = "StrykerOutput/core" }
    "Abstractions"        = @{ config = "stryker-abstractions-config.json"; output = "StrykerOutput/abstractions" }
    "Analyzers"           = @{ config = "stryker-analyzers-config.json"; output = "StrykerOutput/analyzers" }
    "AzureKeyVault"       = @{ config = "stryker-azurekeyvault-config.json"; output = "StrykerOutput/azurekeyvault" }
    "Dapper"              = @{ config = "stryker-dapper-config.json"; output = "StrykerOutput/dapper" }
    "EntityFrameworkCore" = @{ config = "stryker-efcore-config.json"; output = "StrykerOutput/efcore" }
    "MongoDb"             = @{ config = "stryker-mongodb-config.json"; output = "StrykerOutput/mongodb" }
    "MySql"               = @{ config = "stryker-mysql-config.json"; output = "StrykerOutput/mysql" }
    "OpenTelemetry"       = @{ config = "stryker-opentelemetry-config.json"; output = "StrykerOutput/opentelemetry" }
    "Oracle"              = @{ config = "stryker-oracle-config.json"; output = "StrykerOutput/oracle" }
    "Outbox"              = @{ config = "stryker-outbox-config.json"; output = "StrykerOutput/outbox" }
    "PostgreSql"          = @{ config = "stryker-postgresql-config.json"; output = "StrykerOutput/postgresql" }
    "Serilog"             = @{ config = "stryker-serilog-config.json"; output = "StrykerOutput/serilog" }
    "Sqlite"              = @{ config = "stryker-sqlite-config.json"; output = "StrykerOutput/sqlite" }
    "SqlServer"           = @{ config = "stryker-sqlserver-config.json"; output = "StrykerOutput/sqlserver" }
    "Testing"             = @{ config = "stryker-testing-config.json"; output = "StrykerOutput/testing" }
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$testsRoot = Join-Path $repoRoot "tests"
Set-Location $repoRoot

$targets = @()
if ($Package -eq "All") {
    $targets = $packages.Keys
} elseif ($packages.Contains($Package)) {
    $targets = @($Package)
} else {
    Write-Error "Unknown package '$Package'. Available options: $($packages.Keys -join ', '), All"
    exit 1
}

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "  STRYKER.NET LOCAL MUTATION TESTING RUNNER       " -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "Target Packages: $($targets -join ', ')"
Write-Host "Mutation Level : $MutationLevel`n"

dotnet tool restore 2>$null
$useLocalTool = ($LASTEXITCODE -eq 0)

$prevStrykerRun = $env:STRYKER_MUTATION_RUN
$prevStrykerCamel = $env:StrykerMutationRun
$env:STRYKER_MUTATION_RUN = "true"
$env:StrykerMutationRun = "true"
$failed = $false

try {
    foreach ($t in $targets) {
        $entry = $packages[$t]
        $configPath = Join-Path $repoRoot $entry.config
        $outputDir = Join-Path $repoRoot $entry.output

        if (-not (Test-Path $configPath)) {
            Write-Warning "Configuration file '$($entry.config)' not found. Skipping $t."
            continue
        }

        Write-Host "Running Stryker for $t ($($entry.config))..." -ForegroundColor Yellow
        Push-Location $testsRoot
        try {
            if ($useLocalTool) {
                dotnet tool run dotnet-stryker --config-file $configPath --mutation-level $MutationLevel --output $outputDir
            } else {
                dotnet stryker --config-file $configPath --mutation-level $MutationLevel --output $outputDir
            }
            $strykerExit = $LASTEXITCODE
        } finally {
            Pop-Location
        }
        if ($strykerExit -ne 0) {
            Write-Host "[FAIL] Stryker failed or fell below break threshold for $t" -ForegroundColor Red
            $failed = $true
        } else {
            Write-Host "[OK] $t passed Stryker mutation testing." -ForegroundColor Green
        }
    }
} finally {
    if ($null -eq $prevStrykerRun) {
        Remove-Item Env:STRYKER_MUTATION_RUN -ErrorAction SilentlyContinue
    } else {
        $env:STRYKER_MUTATION_RUN = $prevStrykerRun
    }
    if ($null -eq $prevStrykerCamel) {
        Remove-Item Env:StrykerMutationRun -ErrorAction SilentlyContinue
    } else {
        $env:StrykerMutationRun = $prevStrykerCamel
    }
}

if ($failed) {
    Write-Host "`nOne or more packages failed the mutation quality gate." -ForegroundColor Red
    exit 1
}

Write-Host "`nAll tested packages passed the Stryker mutation quality gate!" -ForegroundColor Green
exit 0
