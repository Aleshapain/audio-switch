$ErrorActionPreference = 'Stop'

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'The Windows x64 .NET Framework C# compiler is required.'
}

$dependency = Join-Path $PSScriptRoot 'vendor\svcl-x64.zip'
$expectedHash = '7BA008E9ECE8B3EDA323EF01711E4647EB7F40B28DC25F98B2ED6A738810BFCD'
if ((Get-FileHash -LiteralPath $dependency -Algorithm SHA256).Hash -ne $expectedHash) {
    throw 'The SoundVolumeCommandLine archive does not match the published SHA-256.'
}

$dist = Join-Path $PSScriptRoot 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$source = Join-Path $PSScriptRoot 'AudioSwitch.cs'
$output = Join-Path $dist 'AudioSwitch.exe'
$visualBasic = Join-Path $framework 'Microsoft.VisualBasic.dll'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 "/reference:$visualBasic" "/out:$output" $source
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE."
}

Expand-Archive -LiteralPath $dependency -DestinationPath (Join-Path $dist 'SoundVolumeCommandLine') -Force
Write-Output $output
