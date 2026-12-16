<#
.SYNOPSIS
    Synchronizes WinPDF translations between Git-friendly side-by-side JSON files (translations/<lang>.json)
    and WinUI 3 MRT Core XML resource files (src/WinPDF/Strings/<lang>/Resources.resw).
.DESCRIPTION
    - Export mode: Reads src/WinPDF/Strings/en-US/Resources.resw and existing Strings/<lang>/Resources.resw
      (or existing translations/<lang>.json) to produce/update translations/<lang>.json with the English
      source string immediately above each translated value.
    - Import mode: Reads translations/<lang>.json and generates src/WinPDF/Strings/<lang>/Resources.resw.
#>
[CmdletBinding()]
param(
    [ValidateSet('Export', 'Import', 'ListMissing')]
    [string]$Mode = 'Import',
    [string[]]$Languages,
    [string]$StringsRoot = (Join-Path $PSScriptRoot '..\src\WinPDF\Strings'),
    [string]$TranslationsRoot = (Join-Path $PSScriptRoot '..\translations'),
    [string]$DefaultLanguage = 'en-US'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-ReswOrdered([string]$Path) {
    [xml]$xml = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    $map = [ordered]@{}
    foreach ($node in $xml.root.data) {
        $map[$node.name] = [string]$node.value
    }
    return $map
}

function Escape-ReswValue([string]$Value) {
    if ($null -eq $Value) { return '' }
    $escaped = [System.Security.SecurityElement]::Escape($Value)
    # Preserve explicit newlines as &#10; just like the source en-US/pt-BR .resw files
    $escaped = $escaped -replace "`r`n", '&#10;'
    $escaped = $escaped -replace "`n", '&#10;'
    return $escaped
}

function Write-ReswFile([string]$Path, [string]$Lang, [System.Collections.Specialized.OrderedDictionary]$Entries) {
    $dir = Split-Path -Parent $Path
    if (-not (Test-Path -LiteralPath $dir)) {
        New-Item -ItemType Directory -Path $dir -Force | Out-Null
    }

    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
    [void]$sb.AppendLine('<!--')
    [void]$sb.AppendLine("  WinPDF - $Lang localization.")
    [void]$sb.AppendLine("  Generated from translations/$Lang.json via tools/Sync-Translations.ps1 -Mode Import.")
    [void]$sb.AppendLine('  Do not edit this XML directly if a matching translations/<lang>.json exists.')
    [void]$sb.AppendLine('-->')
    [void]$sb.AppendLine('<root>')
    [void]$sb.AppendLine('  <resheader name="resmimetype"><value>text/microsoft-resx</value></resheader>')
    [void]$sb.AppendLine('  <resheader name="version"><value>2.0</value></resheader>')
    [void]$sb.AppendLine('  <resheader name="reader"><value>System.Resources.ResXResourceReader, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>')
    [void]$sb.AppendLine('  <resheader name="writer"><value>System.Resources.ResXResourceWriter, System.Windows.Forms, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b77a5c561934e089</value></resheader>')

    foreach ($key in $Entries.Keys) {
        $escapedKey = [System.Security.SecurityElement]::Escape([string]$key)
        $escapedVal = Escape-ReswValue ([string]$Entries[$key])
        [void]$sb.AppendLine("  <data name=`"$escapedKey`" xml:space=`"preserve`"><value>$escapedVal</value></data>")
    }

    [void]$sb.AppendLine('</root>')
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($Path, $sb.ToString(), $utf8NoBom)
}

$defaultReswPath = Join-Path $StringsRoot "$DefaultLanguage\Resources.resw"
$enEntries = Read-ReswOrdered $defaultReswPath

if (-not (Test-Path -LiteralPath $TranslationsRoot)) {
    New-Item -ItemType Directory -Path $TranslationsRoot -Force | Out-Null
}

if ($Mode -eq 'Export') {
    if (-not $Languages -or $Languages.Count -eq 0) {
        $Languages = @(Get-ChildItem -LiteralPath $StringsRoot -Directory | Where-Object Name -ne $DefaultLanguage | ForEach-Object { $_.Name })
    }

    foreach ($lang in $Languages) {
        $reswPath = Join-Path $StringsRoot "$lang\Resources.resw"
        $jsonPath = Join-Path $TranslationsRoot "$lang.json"

        $existingMeta = $null
        $existingValues = @{}
        if (Test-Path -LiteralPath $jsonPath) {
            $parsed = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
            $existingMeta = $parsed['_meta']
            if ($parsed.ContainsKey('strings')) {
                foreach ($k in $parsed['strings'].Keys) {
                    $existingValues[$k] = [string]$parsed['strings'][$k]['value']
                }
            }
        }
        if (Test-Path -LiteralPath $reswPath) {
            $reswEntries = Read-ReswOrdered $reswPath
            foreach ($k in $reswEntries.Keys) {
                $existingValues[$k] = $reswEntries[$k]
            }
        }

        $cultureName = try { [System.Globalization.CultureInfo]::GetCultureInfo($lang).NativeName } catch { $lang }
        $meta = if ($existingMeta) {
            $existingMeta
        } else {
            [ordered]@{
                language   = $lang
                nativeName = $cultureName
                status     = if ($lang -eq 'pt-BR') { 'ready' } else { 'beta' }
                source     = if ($lang -eq 'pt-BR') { 'human' } else { 'ai-translated' }
                note       = "Edit only the 'value' fields. Keep placeholders like {0} intact."
            }
        }

        $stringsOut = [ordered]@{}
        foreach ($k in $enEntries.Keys) {
            $val = if ($existingValues.ContainsKey($k)) { $existingValues[$k] } else { '' }
            $stringsOut[$k] = [ordered]@{
                en    = $enEntries[$k]
                value = $val
            }
        }

        $doc = [ordered]@{
            _meta   = $meta
            strings = $stringsOut
        }
        $json = $doc | ConvertTo-Json -Depth 5
        $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
        [System.IO.File]::WriteAllText($jsonPath, $json + "`n", $utf8NoBom)
        Write-Host "Exported $jsonPath ($($stringsOut.Count) keys)" -ForegroundColor Cyan
    }
}
elseif ($Mode -eq 'ListMissing') {
    $jsonFiles = if ($Languages -and $Languages.Count -gt 0) {
        $Languages | ForEach-Object { Get-Item -LiteralPath (Join-Path $TranslationsRoot "$_.json") }
    } else {
        Get-ChildItem -LiteralPath $TranslationsRoot -Filter '*.json'
    }

    foreach ($file in $jsonFiles) {
        $lang = [System.IO.Path]::GetFileNameWithoutExtension($file.Name)
        $parsed = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
        $missing = @()
        foreach ($k in $enEntries.Keys) {
            if (-not $parsed['strings'].ContainsKey($k) -or [string]::IsNullOrWhiteSpace([string]$parsed['strings'][$k]['value'])) {
                $missing += [ordered]@{ key = $k; en = $enEntries[$k] }
            }
        }
        Write-Host "[$lang] $($missing.Count) missing/empty keys" -ForegroundColor Yellow
        if ($missing.Count -gt 0) {
            $missing | ConvertTo-Json -Depth 3 | Write-Host
        }
    }
}
else {
    $jsonFiles = if ($Languages -and $Languages.Count -gt 0) {
        $Languages | ForEach-Object { Get-Item -LiteralPath (Join-Path $TranslationsRoot "$_.json") }
    } else {
        Get-ChildItem -LiteralPath $TranslationsRoot -Filter '*.json'
    }

    foreach ($file in $jsonFiles) {
        $lang = [System.IO.Path]::GetFileNameWithoutExtension($file.Name)
        $parsed = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json -AsHashtable
        if (-not $parsed.ContainsKey('strings')) {
            throw "Invalid translation file '$($file.FullName)': missing 'strings' object."
        }

        $entries = [ordered]@{}
        foreach ($k in $enEntries.Keys) {
            if ($parsed['strings'].ContainsKey($k) -and -not [string]::IsNullOrEmpty([string]$parsed['strings'][$k]['value'])) {
                $entries[$k] = [string]$parsed['strings'][$k]['value']
            }
            else {
                throw "Translation '$lang' is missing key '$k' (or has an empty value)."
            }
        }

        $reswPath = Join-Path $StringsRoot "$lang\Resources.resw"
        Write-ReswFile -Path $reswPath -Lang $lang -Entries $entries
        Write-Host "Imported $lang -> $reswPath ($($entries.Count) keys)" -ForegroundColor Green
    }
}
