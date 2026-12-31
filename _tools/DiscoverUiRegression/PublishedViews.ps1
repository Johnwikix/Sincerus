#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)] [string] $Published)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$pub = (Resolve-Path -LiteralPath $Published).ProviderPath
$reference = Join-Path (Split-Path -Parent $pub) 'build/bin/WinUIMusicPlayer/release_win-x64'
$views = 'App.xbf', 'Style/ComboBoxNMenuFlyoutStyle.xbf', 'View/SubView/Settings/LyricsSettingsControl.xbf',
    'MainWindow.xbf', 'View/MainPage.xbf', 'View/DiscoverPage.xbf', 'View/SubView/AddPlayListDialog.xbf', 'View/SubView/NativePlaylistDialog.xbf',
    'View/HomePage.xbf', 'View/Controls/FeaturedCarousel.xbf', 'View/Controls/HomeSongPreview.xbf', 'View/Controls/MusicDetailControl.xbf', 'View/Controls/MusicListRowControl.xbf',
    'View/Controls/DiscoverDetailBar.xbf', 'View/Controls/DiscoverLayoutView.xbf', 'View/Controls/DiscoverShelf.xbf', 'View/SubView/WebDavConnectionDialog.xbf'
$binary = [Text.Encoding]::Latin1
$priBytes = $binary.GetString([IO.File]::ReadAllBytes((Join-Path $pub 'resources.pri')))
$viewHashes = foreach ($view in $views) {
    $xbf = Join-Path $reference $view
    $xbfBytes = $binary.GetString([IO.File]::ReadAllBytes($xbf))
    if (!$xbfBytes.Length -or !$priBytes.Contains($xbfBytes, [StringComparison]::Ordinal)) {
        throw "$view missing from this build published resources.pri."
    }
    "$((Get-FileHash -LiteralPath $xbf).Hash)  resources.pri!$view"
}
Write-Host "PASS all $($viewHashes.Count) application XBF payloads match the fresh published PRI"
$viewHashes
