param([string]$Version = 'development', [string]$OutputDirectory)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$build = New-Item -ItemType Directory -Path (Join-Path $repo ('.build/windows-' + [guid]::NewGuid().ToString('N'))) -Force
$app = New-Item -ItemType Directory -Path (Join-Path $build.FullName 'application') -Force
$engine = New-Item -ItemType Directory -Path (Join-Path $app.FullName 'engine/sentence-tools') -Force
$payload = New-Item -ItemType Directory -Path (Join-Path $repo 'cmd/voicebridge/payload') -Force
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repo 'out' }
$out = New-Item -ItemType Directory -Path $OutputDirectory -Force
if ($Version -notmatch '^[0-9A-Za-z.-]+$') { throw 'The version contains unsupported characters.' }

dotnet publish (Join-Path $repo 'windows/VoiceBridge.csproj') -c Release -r win-x64 --self-contained false -p:UseAppHost=false -o $app.FullName
if ($LASTEXITCODE -ne 0) { throw 'The Windows application failed to build.' }
Copy-Item -LiteralPath (Get-ChildItem -LiteralPath (Join-Path $repo 'engine') -File |
    Where-Object Extension -In '.mjs', '.js', '.html').FullName -Destination (Split-Path -Parent $engine.FullName)
Copy-Item -LiteralPath (Join-Path $repo 'engine/sentence-tools/review.mjs') -Destination $engine.FullName
Copy-Item -LiteralPath @((Join-Path $repo 'LICENSE'), (Join-Path $repo 'THIRD-PARTY-NOTICES.md')) -Destination $app.FullName
Copy-Item -LiteralPath (Join-Path $repo 'licenses') -Destination $app.FullName -Recurse
$archive = Join-Path $payload.FullName 'application.zip'
if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
[IO.Compression.ZipFile]::CreateFromDirectory($app.FullName, $archive, [IO.Compression.CompressionLevel]::Optimal, $false)
Copy-Item -LiteralPath (Join-Path $repo 'manifest/windows-x64.json') -Destination $payload.FullName -Force

Push-Location -LiteralPath $repo
try {
    $env:CGO_ENABLED = '0'
    $env:GOOS = 'windows'
    $env:GOARCH = 'amd64'
    $artifact = Join-Path $out.FullName 'VoiceBridge-Windows-x64.exe'
    go test ./cmd/voicebridge
    if ($LASTEXITCODE -ne 0) { throw 'Launcher tests failed.' }
    go build -buildvcs=false -trimpath -ldflags "-s -w -H windowsgui -X main.version=$Version" -o $artifact ./cmd/voicebridge
    if ($LASTEXITCODE -ne 0) { throw 'The single-file Windows launcher failed to build.' }
    Get-Item -LiteralPath $artifact
} finally { Pop-Location }
