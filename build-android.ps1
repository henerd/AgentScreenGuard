param([string]$OutputPath = (Join-Path $PSScriptRoot 'dist\ScreenGuard-Emergency.apk'))
$ErrorActionPreference = 'Stop'
$signingRoot = Join-Path $env:LOCALAPPDATA 'AgentScreenGuard\build'
$keyPath = Join-Path $signingRoot 'android-emergency.p12'
$passwordPath = Join-Path $signingRoot 'android-signing.dat'
[void][IO.Directory]::CreateDirectory($signingRoot)
if ((Test-Path -LiteralPath $keyPath) -and -not (Test-Path -LiteralPath $passwordPath)) {
    throw '기존 Android 서명키의 암호 파일이 없습니다. 기존 서명키를 복구하세요.'
}
if (-not (Test-Path -LiteralPath $passwordPath)) {
    $random = [byte[]]::new(32)
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($random) } finally { $rng.Dispose() }
    $secret = ConvertTo-SecureString ([Convert]::ToBase64String($random)) -AsPlainText -Force
    ConvertFrom-SecureString $secret | Set-Content -LiteralPath $passwordPath -Encoding utf8
}
$securePassword = (Get-Content -LiteralPath $passwordPath -Raw).Trim() | ConvertTo-SecureString
$password = [Net.NetworkCredential]::new('', $securePassword).Password
$oldKey = $env:SCREEN_GUARD_ANDROID_KEYSTORE
$oldPassword = $env:SCREEN_GUARD_ANDROID_STORE_PASSWORD
$oldSdk = $env:ANDROID_HOME
$oldSdkRoot = $env:ANDROID_SDK_ROOT
$stageBase = [IO.Path]::GetFullPath((Join-Path $signingRoot 'android-projects'))
$stage = [IO.Path]::GetFullPath((Join-Path $stageBase ([guid]::NewGuid().ToString('N'))))
if (-not $stage.StartsWith($stageBase + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Android 빌드 경로 확인 실패' }
[void][IO.Directory]::CreateDirectory((Join-Path $stage 'app'))
foreach ($name in @('settings.gradle', 'build.gradle', 'gradle.properties', 'gradlew', 'gradlew.bat')) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot ('android\' + $name)) -Destination (Join-Path $stage $name)
}
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'android\gradle') -Destination $stage -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'android\app\src') -Destination (Join-Path $stage 'app') -Recurse
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'android\app\build.gradle') -Destination (Join-Path $stage 'app\build.gradle')
$buildSucceeded = $false
try {
    if (-not $env:ANDROID_HOME) { $env:ANDROID_HOME = 'C:\Users\User\.codex\toolchains\android-sdk' }
    if (-not $env:ANDROID_SDK_ROOT) { $env:ANDROID_SDK_ROOT = $env:ANDROID_HOME }
    $env:SCREEN_GUARD_ANDROID_KEYSTORE = $keyPath
    $env:SCREEN_GUARD_ANDROID_STORE_PASSWORD = $password
    if (-not (Test-Path -LiteralPath $keyPath)) {
        & keytool -genkeypair -keystore $keyPath -storetype PKCS12 -alias screenguard -keyalg RSA -keysize 3072 -validity 10000 -dname 'CN=Screen Guard Emergency, O=henerd' -storepass:env SCREEN_GUARD_ANDROID_STORE_PASSWORD -keypass:env SCREEN_GUARD_ANDROID_STORE_PASSWORD
        if ($LASTEXITCODE -ne 0) { throw 'Android 서명키 생성 실패' }
    }
    Push-Location $stage
    try {
        & .\gradlew.bat --no-daemon :app:assembleRelease :app:testDebugUnitTest :app:lintRelease
        if ($LASTEXITCODE -ne 0) { throw 'Android 빌드 또는 검사 실패' }
    } finally { Pop-Location }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputPath)))
    Copy-Item -LiteralPath (Join-Path $stage 'app\build\outputs\apk\release\app-release.apk') -Destination $OutputPath -Force
    $signer = Join-Path $env:ANDROID_HOME 'build-tools\36.0.0\apksigner.bat'
    $signatureResult = @(& $signer verify --verbose --print-certs $OutputPath 2>&1)
    if ($LASTEXITCODE -ne 0) { $signatureResult | Write-Output; throw 'APK 서명 확인 실패' }
    Write-Output 'APK 서명 검증 PASS'
    $signatureResult | Where-Object { $_ -match '^Signer #1 certificate SHA-256 digest:' } | Write-Output
    $hash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($OutputPath + '.sha256', $hash + '  ' + [IO.Path]::GetFileName($OutputPath) + [Environment]::NewLine)
    $buildSucceeded = $true
    Write-Output $OutputPath
} finally {
    $env:SCREEN_GUARD_ANDROID_KEYSTORE = $oldKey
    $env:SCREEN_GUARD_ANDROID_STORE_PASSWORD = $oldPassword
    $env:ANDROID_HOME = $oldSdk
    $env:ANDROID_SDK_ROOT = $oldSdkRoot
    $password = $null
    $securePassword = $null
    if ($buildSucceeded -and $stage.StartsWith($stageBase + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $stage -Recurse -Force -ErrorAction SilentlyContinue
    }
}
