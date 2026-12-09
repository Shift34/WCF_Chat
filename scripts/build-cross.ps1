param(
    [ValidateSet("desktop", "android", "all")]
    [string]$Target = "all",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

function Build-Desktop {
    Write-Host "== ChatClient.Cross.Desktop ($Configuration) ==" -ForegroundColor Cyan
    dotnet build (Join-Path $root "ChatClient.Cross.Desktop\ChatClient.Cross.Desktop.csproj") -c $Configuration --nologo
    $exe = Join-Path $root "ChatClient.Cross.Desktop\bin\$Configuration\net8.0\ChatClient.Cross.Desktop.exe"
    Write-Host "Готово: $exe"
}

function Build-Android {
    Write-Host "== ChatClient.Cross.Android ($Configuration, APK) ==" -ForegroundColor Cyan
    dotnet publish (Join-Path $root "ChatClient.Cross.Android\ChatClient.Cross.Android.csproj") `
        -c $Configuration -f net8.0-android -p:AndroidPackageFormat=apk --nologo
    $apkDir = Join-Path $root "ChatClient.Cross.Android\bin\$Configuration\net8.0-android"
    Get-ChildItem -Path $apkDir -Filter "*.apk" -Recurse | ForEach-Object {
        Write-Host "APK: $($_.FullName)"
    }
}

switch ($Target) {
    "desktop" { Build-Desktop }
    "android" { Build-Android }
    default {
        Build-Desktop
        Build-Android
    }
}

Write-Host ""
Write-Host "Сервер: dotnet run --project ChatServer" -ForegroundColor Yellow
Write-Host "Desktop: dotnet run --project ChatClient.Cross.Desktop" -ForegroundColor Yellow
Write-Host "Hub URL: `$env:CHAT_HUB_URL = 'http://YOUR_IP:8080/chat' (по умолчанию localhost / 10.0.2.2 на эмуляторе)" -ForegroundColor Yellow