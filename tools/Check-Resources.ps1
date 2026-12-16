<#
.SYNOPSIS
    Verifies that every localized Resources.resw has the same keys and format placeholders as en-US,
    and that every translations/<lang>.json file is in sync with its corresponding Resources.resw.
.DESCRIPTION
    Exits with code 1 when any language is out of sync, has mismatched {0}/{1} placeholders,
    or differs from translations/<lang>.json.
#>
[CmdletBinding()]
param(
    [string]$StringsRoot = (Join-Path $PSScriptRoot '..\src\WinPDF\Strings'),
    [string]$TranslationsRoot = (Join-Path $PSScriptRoot '..\translations'),
    [string]$DefaultLanguage = 'en-US'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ResourceMap([string]$Path) {
    [xml]$xml = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    $map = @{}
    foreach ($node in $xml.root.data) {
        $map[$node.name] = [string]$node.value
    }
    return $map
}

function Get-Placeholders([string]$Text) {
    $matches = [regex]::Matches($Text, '\{(\d+)(?::[^}]+)?\}')
    return @($matches | ForEach-Object { $_.Value } | Sort-Object -Unique)
}

$defaultFile = Join-Path $StringsRoot "$DefaultLanguage\Resources.resw"
$defaultMap = Get-ResourceMap $defaultFile
$defaultKeys = @($defaultMap.Keys | Sort-Object)
$failed = $false

Get-ChildItem -LiteralPath $StringsRoot -Directory | Where-Object Name -ne $DefaultLanguage | ForEach-Object {
    $lang = $_.Name
    $file = Join-Path $_.FullName 'Resources.resw'
    $map = Get-ResourceMap $file
    $keys = @($map.Keys | Sort-Object)

    $missing = @($defaultKeys | Where-Object { $_ -notin $keys })
    $extra = @($keys | Where-Object { $_ -notin $defaultKeys })
    $placeholderErrors = @()

    foreach ($k in $defaultKeys) {
        if ($map.ContainsKey($k)) {
            $expectedPh = (Get-Placeholders $defaultMap[$k]) -join ','
            $actualPh = (Get-Placeholders $map[$k]) -join ','
            if ($expectedPh -ne $actualPh) {
                $placeholderErrors += "  placeholder mismatch on '$k': expected [$expectedPh], got [$actualPh]"
            }
        }
    }

    $syncErrors = @()
    $jsonPath = Join-Path $TranslationsRoot "$lang.json"
    if (Test-Path -LiteralPath $jsonPath) {
        $parsed = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
        if (-not $parsed.ContainsKey('strings')) {
            $syncErrors += "  invalid JSON in translations/$lang.json (missing 'strings')"
        }
        else {
            $jsonStrings = $parsed['strings']
            foreach ($k in $defaultKeys) {
                if (-not $jsonStrings.ContainsKey($k)) {
                    $syncErrors += "  missing in translations/$lang.json: $k"
                }
                elseif ($map.ContainsKey($k) -and ([string]$jsonStrings[$k]['value'] -ne [string]$map[$k])) {
                    $syncErrors += "  out of sync between translations/$lang.json and Strings/$lang/Resources.resw on '$k' (run Sync-Translations.ps1 -Mode Import)"
                }
            }
        }
    }

    if ($missing.Count -gt 0 -or $extra.Count -gt 0 -or $placeholderErrors.Count -gt 0 -or $syncErrors.Count -gt 0) {
        $failed = $true
        Write-Host "[$lang] validation failed:" -ForegroundColor Red
        $missing | ForEach-Object { Write-Host "  missing: $_" }
        $extra | ForEach-Object { Write-Host "  extra:   $_" }
        $placeholderErrors | ForEach-Object { Write-Host $_ }
        $syncErrors | Select-Object -First 10 | ForEach-Object { Write-Host $_ }
        if ($syncErrors.Count -gt 10) {
            Write-Host "  ... and $($syncErrors.Count - 10) more sync differences."
        }
    }
    else {
        Write-Host "[$lang] OK ($($keys.Count) keys)" -ForegroundColor Green
    }
}

if ($failed) { exit 1 }
