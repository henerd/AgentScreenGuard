$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$output = Join-Path $PSScriptRoot 'SmokeTest.exe'
$icon = Join-Path $PSScriptRoot '..\assets\app.ico'
$sources = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '..') -Filter '*.cs' -File | Sort-Object Name | ForEach-Object FullName
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /utf8output /define:INPUT_TEST /main:AgentScreenGuard.SmokeTest "/out:$output" "/resource:$icon,AgentScreenGuard.AppIcon" "/resource:$PSScriptRoot\..\lib\QRCoder.dll,ScreenGuard.QRCoder" "/r:$PSScriptRoot\..\lib\QRCoder.dll" /r:Microsoft.CSharp.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Security.dll /r:System.Core.dll /r:System.Net.Http.dll /r:System.Web.Extensions.dll @sources (Join-Path $PSScriptRoot 'SmokeTest.cs') (Join-Path $PSScriptRoot 'InputProtectionTests.cs') (Join-Path $PSScriptRoot 'InputStateTests.cs') (Join-Path $PSScriptRoot 'WatchdogTests.cs')
if ($LASTEXITCODE -ne 0) { throw '검증 도구 빌드 실패' }
Write-Output $output
