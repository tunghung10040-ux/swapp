param([string]$Root=(Split-Path -Parent $PSScriptRoot))
$ErrorActionPreference='Stop'
$out='C:\Swapp-Installer'; $icon=Join-Path $Root 'src\Filee.App\Assets\Icons\swapp-logo.png'
New-Item -ItemType Directory -Force $out | Out-Null
function Publish-Bundle([string]$rid,[string]$zip) {
  $publish=Join-Path $out "publish-$rid"; dotnet publish (Join-Path $Root 'src\Filee.App\Filee.App.csproj') -c Release -r $rid --self-contained true -o $publish
  $app=Join-Path $out "Swapp-$rid.app"; $contents=Join-Path $app 'Contents'; $mac=Join-Path $contents 'MacOS'; $res=Join-Path $contents 'Resources'
  Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $mac,$res | Out-Null
  Copy-Item (Join-Path $publish '*') $mac -Recurse -Force; Copy-Item (Join-Path $Root 'installer\macos\Info.plist') $contents; Copy-Item $icon (Join-Path $res 'swapp.icns'); Copy-Item (Join-Path $Root 'LICENSE') (Join-Path $res 'LICENSE')
  Compress-Archive -Path $app -DestinationPath (Join-Path $out $zip) -Force
}
Publish-Bundle 'osx-arm64' 'Swapp-v1.0-macOS-AppleSilicon.zip'
Publish-Bundle 'osx-x64' 'Swapp-v1.0-macOS-Intel.zip'
