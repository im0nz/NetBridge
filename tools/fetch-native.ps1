# Downloads wintun.dll and tun2socks.exe into src/NetBridge/Resources
# (they are embedded into NetBridge.exe at build time).
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = Split-Path -Parent $PSScriptRoot
$dest = Join-Path $root 'src\NetBridge\Resources'
New-Item -ItemType Directory -Force $dest | Out-Null

$tmp = Join-Path ([IO.Path]::GetTempPath()) ('nb_native_' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $tmp | Out-Null

try {
    Write-Host '>> Wintun'
    $wz = Join-Path $tmp 'wintun.zip'
    Invoke-WebRequest 'https://www.wintun.net/builds/wintun-0.14.1.zip' -OutFile $wz
    Expand-Archive $wz -DestinationPath (Join-Path $tmp 'wintun') -Force
    Copy-Item (Join-Path $tmp 'wintun\wintun\bin\amd64\wintun.dll') (Join-Path $dest 'wintun.dll') -Force

    Write-Host '>> tun2socks'
    $tz = Join-Path $tmp 'tun2socks.zip'
    Invoke-WebRequest 'https://github.com/xjasonlyu/tun2socks/releases/latest/download/tun2socks-windows-amd64.zip' -OutFile $tz
    Expand-Archive $tz -DestinationPath (Join-Path $tmp 'tun2socks') -Force
    $exe = Get-ChildItem (Join-Path $tmp 'tun2socks') -Filter '*.exe' -Recurse | Select-Object -First 1
    if (-not $exe) { throw 'tun2socks exe not found in archive' }
    Copy-Item $exe.FullName (Join-Path $dest 'tun2socks.exe') -Force

    Write-Host "Done. Files in $dest"
}
finally {
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
