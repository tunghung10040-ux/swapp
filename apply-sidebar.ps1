# Sidebar bottom, from the bottom up: collapse button, version, Kaisa logo (72x48).
# Run from the repo folder: powershell -ExecutionPolicy Bypass -File apply-sidebar.ps1
param([string]$Logo = (Join-Path $env:USERPROFILE 'Downloads\logo kaisa.png'))
$ErrorActionPreference = 'Stop'

$view = Join-Path (Get-Location) 'src\Filee.App\Views\MainWindow.axaml'
$assets = Join-Path (Get-Location) 'src\Filee.App\Assets\Images'
if (-not (Test-Path $view)) { throw "Run this from the repo folder (MainWindow.axaml not found)." }
if (-not (Test-Path -LiteralPath $Logo)) { throw "Logo not found: $Logo" }

$text = [IO.File]::ReadAllText($view)
if ($text.Contains('kaisa.png')) {
    New-Item -ItemType Directory -Force $assets | Out-Null
    Copy-Item -LiteralPath $Logo (Join-Path $assets 'kaisa.png') -Force
    Write-Host 'Sidebar already changed; logo updated.'
    return
}
$nl = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }

# 1. The collapse button (and its comment) is taken out...
$toggle = [regex]::Match($text, '(?s)(?:[ \t]*<!--(?:(?!-->).)*?-->\s*)?[ \t]*<Button DockPanel\.Dock="Bottom" Classes="icon navtoggle".*?</Button>[ \t]*\r?\n')
# 2. ...and so is the version label.
$version = [regex]::Match($text, '[ \t]*<TextBlock x:Name="VersionLabel"[^>]*/>[ \t]*\r?\n')
if (-not $toggle.Success -or -not $version.Success) { throw 'MainWindow.axaml differs from what was expected; nothing changed.' }
$button = [regex]::Match($toggle.Value, '(?s)<Button .*?</Button>').Value
$button = $button -replace 'Margin="0,8,0,0"', 'Margin="0,8,0,0" HorizontalAlignment="Center"'
$text = $text.Replace($toggle.Value, '').Replace($version.Value, '')

# 3. Put them first among the bottom-docked controls: the first one declared is the lowest.
$anchor = [regex]::Match($text, '(?:[ \t]*<!--[^\r\n]*-->[ \t]*\r?\n)?[ \t]*<StackPanel DockPanel\.Dock="Bottom"')
if (-not $anchor.Success) { throw 'Bottom panel not found; nothing changed.' }
$block = @(
    '        <!-- Bottom up: collapse button, version, logo. -->'
    "        $button"
    '        <StackPanel DockPanel.Dock="Bottom" Spacing="6" Margin="0,12,0,0" IsVisible="{Binding !IsNavCollapsed}">'
    '          <Image Source="/Assets/Images/kaisa.png" Width="72" Height="48" Stretch="Uniform" HorizontalAlignment="Center" />'
    '          <TextBlock x:Name="VersionLabel" Classes="caption" HorizontalAlignment="Center" Text="{Binding VersionText}" />'
    '        </StackPanel>'
    ''
) -join $nl
$text = $text.Insert($anchor.Index, $block)
$null = [xml]$text   # stops here if the result is not well formed

New-Item -ItemType Directory -Force $assets | Out-Null
Copy-Item -LiteralPath $Logo (Join-Path $assets 'kaisa.png') -Force
Copy-Item $view "$view.bak" -Force
[IO.File]::WriteAllText($view, $text, (New-Object Text.UTF8Encoding($false)))
Write-Host 'Done. Backup: MainWindow.axaml.bak'
