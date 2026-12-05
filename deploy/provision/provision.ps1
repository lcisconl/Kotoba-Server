<#
.SYNOPSIS
  Downloads, verifies and unpacks Kotoba's dictionaries and models (Windows dev machine).

.EXAMPLE
  .\deploy\provision\provision.ps1                       # into .\data
  .\deploy\provision\provision.ps1 -DataRoot D:\kotoba   # elsewhere
  .\deploy\provision\provision.ps1 -IncludeOptional      # also the 2.5 GB LLM

  Idempotent: finished files are skipped, partial downloads resume (curl -C -).
#>
param(
  [string]$DataRoot = (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'data'),
  [switch]$IncludeOptional,
  [string[]]$Only
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$manifest = Get-Content -Raw -Encoding utf8 (Join-Path $PSScriptRoot 'manifest.json') | ConvertFrom-Json
New-Item -ItemType Directory -Force $DataRoot | Out-Null
$DataRoot = (Resolve-Path $DataRoot).Path
Write-Host "Data root: $DataRoot"

# Windows PowerShell turns native stderr into error records when output is redirected; with
# ErrorActionPreference=Stop that aborts. Run native tools with a local 'Continue' instead.
function Invoke-Native([scriptblock]$Block) {
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try { & $Block 2>&1 | ForEach-Object { if ($_ -is [System.Management.Automation.ErrorRecord]) { "$_" } else { $_ } } | Out-Host }
  finally { $ErrorActionPreference = $prev }
}

function Get-Sha256([string]$Path) { (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant() }

function Test-Extracted($f) {
  if (-not $f.extract) { return $false }
  $to = Join-Path $DataRoot $f.extract.to
  switch ($f.extract.type) {
    'zip-files' { foreach ($n in $f.extract.files) { if (-not (Test-Path (Join-Path $to $n))) { return $false } }; return $true }
    'tgz-single' { return (Test-Path $to) }
  }
  return $false
}

function Expand-Entry($f, [string]$archive) {
  $to = Join-Path $DataRoot $f.extract.to
  switch ($f.extract.type) {
    'zip-files' {
      New-Item -ItemType Directory -Force $to | Out-Null
      $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
      try {
        foreach ($name in $f.extract.files) {
          $entry = $zip.Entries | Where-Object { $_.Name -eq $name } | Sort-Object { $_.FullName.Length } | Select-Object -First 1
          if (-not $entry) { Write-Warning "  $name not found in $($f.id)"; continue }
          Write-Host "  extract $($entry.FullName)"
          [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, (Join-Path $to $name), $true)
        }
      } finally { $zip.Dispose() }
    }
    'tgz-single' {
      $tmp = Join-Path $DataRoot ('downloads/tmp-' + $f.id)
      Remove-Item -Recurse -Force $tmp -ErrorAction SilentlyContinue
      New-Item -ItemType Directory -Force $tmp | Out-Null
      Invoke-Native { tar -xzf $archive -C $tmp }
      if ($LASTEXITCODE -ne 0) { throw "tar failed for $($f.id)" }
      $file = Get-ChildItem -Recurse -File $tmp | Sort-Object Length -Descending | Select-Object -First 1
      New-Item -ItemType Directory -Force (Split-Path -Parent $to) | Out-Null
      Move-Item -Force $file.FullName $to
      Remove-Item -Recurse -Force $tmp
    }
  }
}

$failed = @()
foreach ($f in $manifest.files) {
  if ($Only -and ($Only -notcontains $f.id)) { continue }
  if ($f.optional -and -not $IncludeOptional) { Write-Host "skip (optional) $($f.id)"; continue }
  $dest = Join-Path $DataRoot $f.dest
  if ((Test-Extracted $f)) { Write-Host "ok   $($f.id) (extracted)"; continue }
  try {
    if (Test-Path $dest) {
      $len = (Get-Item $dest).Length
      if ($f.sha256 -and (Get-Sha256 $dest) -eq $f.sha256) { Write-Host "ok   $($f.id)" }
      elseif (-not $f.sha256 -and $len -gt 0) { Write-Host "ok   $($f.id) (unpinned, $len bytes)" }
      else { Remove-Item -Force $dest }
    }
    if (-not (Test-Path $dest)) {
      New-Item -ItemType Directory -Force (Split-Path -Parent $dest) | Out-Null
      $part = "$dest.part"
      Write-Host "get  $($f.id)  ($([math]::Round($f.size / 1MB, 1)) MB)"
      Invoke-Native { curl.exe -fsSL --retry 5 --retry-delay 5 -C - -o $part $f.url }
      if ($LASTEXITCODE -ne 0) { throw "download failed (curl exit $LASTEXITCODE)" }
      if ($f.sha256) {
        $sha = Get-Sha256 $part
        if ($sha -ne $f.sha256) { Remove-Item -Force $part; throw "sha256 mismatch: got $sha" }
      } else {
        Write-Host "     sha256 $(Get-Sha256 $part) (not pinned)"
      }
      Move-Item -Force $part $dest
    }
    if ($f.extract) {
      Expand-Entry $f $dest
      if ($f.deleteAfterExtract -and (Test-Extracted $f)) { Remove-Item -Force $dest }
    }
  } catch {
    Write-Warning "FAIL $($f.id): $_"
    $failed += $f.id
  }
}

if ($failed.Count) { Write-Error "Failed: $($failed -join ', ')"; exit 1 }
Write-Host 'All files present.'
