#requires -Version 7.0
[CmdletBinding()]
param([string] $Repo = (Join-Path $PSScriptRoot '../..'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Repo = (Resolve-Path -LiteralPath $Repo).ProviderPath
$xaml = 'http://schemas.microsoft.com/winfx/2006/xaml'
$keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$files = & git -C $Repo -c core.quotepath=false ls-files --cached --others --exclude-standard -- '*.cs' '*.xaml'
if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate application files.' }

foreach ($relative in $files) {
    if ($relative -match '^(_tools|External|references|docs|artifacts|bin|obj|AppPackages)/') { continue }
    $file = Join-Path $Repo $relative
    if (![IO.File]::Exists($file)) { continue }
    $text = [IO.File]::ReadAllText($file)
    if ($relative.EndsWith('.xaml')) {
        if ($text -cmatch '\{Binding(?:\s|\})') { throw "Runtime binding in $relative" }
        $pattern = 'ToolUtils\.GetString\s*\(\s*''([^''\r\n]+)''\s*\)'
    } else {
        $pattern = 'ToolUtils\.GetString\s*\(\s*"([^"\r\n]+)"\s*\)'
    }
    foreach ($call in [regex]::Matches($text, $pattern)) {
        $key = $call.Groups[1].Value
        if ($key.Contains('.')) { throw "$relative uses a property resource with GetString($key)" }
        [void] $keys.Add($key)
    }
}

$lyrics = [xml][IO.File]::ReadAllText((Join-Path $Repo 'View/SubView/Settings/LyricsSettingsControl.xaml'))
foreach ($uid in 'EasingTypeDescription', 'EaseModeDescription') {
    $labels = @($lyrics.SelectNodes("//*[local-name()='TextBlock']") | Where-Object { $_.GetAttribute('Uid', $xaml) -ceq $uid })
    if ($labels.Count -ne 1) { throw "Expected a single lyrics description for $uid" }
    [void] $keys.Add("$uid.Text")
}

$languages = Get-ChildItem -LiteralPath (Join-Path $Repo 'Strings') -Directory
foreach ($tag in 'de', 'en', 'es', 'ja', 'ru', 'tr', 'zh-CN') {
    if ($tag -cnotin $languages.Name) { throw "Missing resource directory for $tag" }
}
foreach ($language in $languages) {
    $resources = [xml][IO.File]::ReadAllText((Join-Path $language.FullName 'Resources.resw'))
    $defined = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $resources.SelectNodes('/root/data')) {
        $name = $item.GetAttribute('name')
        if (!$defined.Add($name)) { throw "Duplicate resource $name in $language" }
        if ($keys.Contains($name) -and [string]::IsNullOrWhiteSpace($item.value)) { throw "Empty resource $name in $language" }
    }
    foreach ($key in $keys) {
        if (!$defined.Contains($key)) { throw "Missing resource $key in $language" }
    }
}

$style = [xml][IO.File]::ReadAllText((Join-Path $Repo 'Style/ComboBoxNMenuFlyoutStyle.xaml'))
$app = [xml][IO.File]::ReadAllText((Join-Path $Repo 'App.xaml'))
if ($style.DocumentElement.GetAttribute('Class', $xaml) -cne 'WinUIMusicPlayer.ComboBoxNMenuFlyoutStyle' -or
    !$app.SelectSingleNode("//*[local-name()='ComboBoxNMenuFlyoutStyle' and namespace-uri()='using:WinUIMusicPlayer']")) {
    throw 'App.xaml must instantiate the compiled flyout resource dictionary.'
}
foreach ($type in 'MenuFlyoutItem', 'ToggleMenuFlyoutItem', 'RadioMenuFlyoutItem') {
    $labels = @($style.SelectNodes("//*[local-name()='ControlTemplate' and @TargetType='$type']//*[local-name()='TextBlock']") |
        Where-Object { $_.GetAttribute('Name', $xaml) -ceq 'KeyboardAcceleratorTextBlock' })
    if ($labels.Count -ne 1 -or
        $labels[0].GetAttribute('MinWidth') -cnotmatch '^\{x:Bind\s+TemplateSettings\.KeyboardAcceleratorTextMinWidth,\s*Mode=OneTime\}$' -or
        $labels[0].GetAttribute('Loaded') -cne 'AcceleratorTextLoaded') {
        throw "Missing compiled accelerator width binding for $type"
    }
}
Write-Host "PASS UI resources, $($keys.Count) required keys in $($languages.Count) languages, and three flyout templates."
