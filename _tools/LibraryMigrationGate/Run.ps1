#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('All', 'Source', 'RepeatScan', 'Publish')]
    [string] $Check = 'All',
    [string] $CsWinRTSource,
    [string] $ScratchRoot,
    [string] $DiscoverUiEvidence,
    [ValidateSet('Internal','OptIn')]
    [string] $DiscoverUiStage = 'Internal',
    [switch] $DownloadCsWinRT,
    [switch] $Offline
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (-not $IsWindows -or -not [Environment]::Is64BitProcess) {
    throw 'Library migration checks require Windows x64 PowerShell and the .NET 11 x64 SDK.'
}
if ($DownloadCsWinRT -and ($CsWinRTSource -or $Offline)) { throw 'The download requires online mode and no local package source.' }

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$dotnet = (Get-Command dotnet -CommandType Application -TotalCount 1).Source
$caller = (Get-Location).ProviderPath
if (!$DiscoverUiEvidence -and $DiscoverUiStage -ne 'Internal') { throw '-DiscoverUiStage requires -DiscoverUiEvidence.' }
if ($DiscoverUiEvidence) {
    if ($Check -notin 'All', 'Publish') { throw '-DiscoverUiEvidence requires the Publish or All gate.' }
    $DiscoverUiEvidence = [IO.Path]::GetFullPath($DiscoverUiEvidence, $caller)
    if (Test-Path -LiteralPath $DiscoverUiEvidence) { throw "Discover UI evidence directory already exists: $DiscoverUiEvidence" }
}
if (-not $ScratchRoot) { $ScratchRoot = Join-Path $repo 'artifacts' }
$artifactParent = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($ScratchRoot, $caller)).FullName
$scratch = [IO.Directory]::CreateDirectory((Join-Path $artifactParent ("lm-" + [Guid]::NewGuid().ToString('N').Substring(0, 12)))).FullName
$build = Join-Path $scratch 'build'
$restore = @()
$buildOptions = @('-m:1', '-nr:false', '-p:UseSharedCompilation=false', '-v:minimal', '-clp:ErrorsOnly')
if ($Offline) { $restore += @('-p:NuGetAudit=false', '-p:RestoreIgnoreFailedSources=true') }
$previousNuGetScratch = $env:NUGET_SCRATCH
$previousTemp = $env:TEMP
$previousTmp = $env:TMP

function Invoke-DotNet {
    & $dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed with exit code $LASTEXITCODE." }
}

function Get-RegressionProjects {
    $projectFiles = & git -C $repo ls-files --cached --others --exclude-standard -- '*.csproj'
    if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate the migration regression projects.' }

    foreach ($relative in $projectFiles | Sort-Object -Unique) {
        $path = Join-Path $repo $relative
        if (-not (Test-Path -LiteralPath $path)) { continue }
        [xml] $project = Get-Content -LiteralPath $path -Raw
        $includes = @($project.SelectNodes("//Compile[@Include]") | ForEach-Object {
            $_.GetAttribute('Include').Replace('\', '/') -split ';' | ForEach-Object { $_.Trim() }
        } | Where-Object { $_ -match '(^|/)Services/LibraryDatabaseMigration[^/]*\.cs$' })
        if ($includes.Count -eq 0) { continue }
        if ($includes.Count -ne 1 -or $includes[0] -notmatch '/LibraryDatabaseMigration\*\.cs$') {
            throw "$relative must include Services/LibraryDatabaseMigration*.cs so future partials also compile."
        }
        $path
    }
}

function Build-Regression([string] $project, [string[]] $properties = @()) {
    Write-Host "Build $([IO.Path]::GetFileNameWithoutExtension($project))"
    Invoke-DotNet build $project -c Release '-p:Platform=x64' --artifacts-path $build @buildOptions @restore @properties
}

function Run-Regression([string] $project, [string[]] $arguments, [string] $recordPrefix) {
    Write-Host "Run $([IO.Path]::GetFileNameWithoutExtension($project)) $($arguments -join ' ')"
    $runArgs = @('run', '--project', $project, '-c', 'Release', '-p:Platform=x64',
        '--artifacts-path', $build, '--no-build', '--no-restore', '--') + $arguments
    if (-not $recordPrefix) {
        Invoke-DotNet @runArgs
        return
    }

    $records = @(Invoke-DotNet @runArgs | ForEach-Object {
        Write-Host $_
        if ($_.StartsWith($recordPrefix, [StringComparison]::Ordinal)) { $_.Substring($recordPrefix.Length) }
    })
    if ($records.Count -ne 1 -or ($records[0] | ConvertFrom-Json).SchemaVersion -ne 1) {
        throw "Expected one version 1 report with prefix $recordPrefix."
    }
}

function Run-PublishedMigration {
    $publish = Join-Path $scratch 'published'
    $packages = Join-Path $scratch 'packages'
    Write-Host "Publish a fresh Release/x64 build to $publish"
    Invoke-DotNet publish (Join-Path $repo 'WinUIMusicPlayer.csproj') -c Release -r win-x64 '-p:Platform=x64' `
        '-p:PublishTrimmed=true' '-p:PublishReadyToRun=true' '-p:AppxSymbolPackageEnabled=false' `
        '-p:GenerateTemporaryStoreCertificate=false' "-p:AppxPackageDir=$packages/" `
        --artifacts-path $build -o $publish @buildOptions @restore

    $application = Join-Path $publish 'Sincerus.dll'
    $packagedCli = Join-Path $publish 'Sincerus.Cli.exe'
    if (-not (Test-Path -LiteralPath $packagedCli) -or -not (Test-Path -LiteralPath (Join-Path $publish 'e_sqlite3.dll'))) {
        throw 'Release package is missing the NativeAOT CLI or its native SQLite library.'
    }
    foreach ($file in 'SKILL.md','agents/openai.yaml','references/commands.md') {
        $relative = "skills/sincerus-library/$file"
        if ((Get-FileHash -LiteralPath (Join-Path $repo $relative)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $publish $relative)).Hash) { throw "Stale skill file $relative" }
    }
    Write-Host 'PASS packaged Sincerus library skill'
    foreach ($icon in 'icon.ico','last.ico','next.ico','play.ico','stop.ico') {
        $relative = "Assets/$icon"
        if ((Get-FileHash -LiteralPath (Join-Path $repo $relative)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $publish $relative)).Hash) { throw "Missing or stale shell icon $icon" }
    }
    Write-Host 'PASS packaged tray and taskbar icons'
    if ((Get-FileHash -LiteralPath (Join-Path $repo 'Libraries/Jint/LICENSE.txt')).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $publish 'Licenses/Jint.txt')).Hash) {
        throw 'Missing or stale Licenses/Jint.txt in published output.'
    }
    Write-Host 'PASS packaged Jint license'
    $outside = & $packagedCli library status --mode offline --json
    if ($LASTEXITCODE -ne 3 -or ($outside | ConvertFrom-Json).code -ne 'package_required') {
        throw 'The normal CLI must reject an unpackaged process before opening a library.'
    }
    Write-Host 'PASS packaged CLI payload, rejects missing package identity'
    & (Join-Path $PSScriptRoot 'CommandContract.ps1') -Cli $packagedCli -Scratch $scratch
    $collections = Join-Path $repo '_tools/AutomationCollectionRegression/AutomationCollectionRegression.csproj'
    Build-Regression $collections
    Run-Regression $collections @('--verify-publish',$application)
    $fingerprint = Get-FileHash -LiteralPath $application -Algorithm SHA256
    Write-Host "Published DLL $($fingerprint.Path) (SHA256 $($fingerprint.Hash))"
    $stream = [IO.File]::OpenRead($application)
    try {
        $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
        try {
            $native = $pe.PEHeaders.CorHeader.ManagedNativeHeaderDirectory
            if ($pe.PEHeaders.CoffHeader.Machine -ne [System.Reflection.PortableExecutable.Machine]::Amd64 -or
                $native.Size -lt 4 -or
                [BitConverter]::ToUInt32([byte[]]$pe.GetSectionData($native.RelativeVirtualAddress).GetContent(0, 4), 0) -ne 0x00525452) {
                throw 'Expected a ReadyToRun image for the published product.'
            }
            # 真实对话框由隔离 MSIX 加载。这里另核对正式剪裁产物的绑定、授权与文件恢复入口。
            $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            $required = @{
                LibraryAccessViewModel = @('get_AccessIndex','set_AccessIndex','get_CanChange','get_HasError','get_Error','Start','GrantExpired','StopAsync',
                    'InitializeOnboarding','RefreshOnboardingStatus','CopyInstallSkillPrompt','CopyMcpConfig','CopyPrompt')
                GeneralSettingsControl = @('get_LibraryAccess','OpenAliases_Click',
                    'OpenSkillFolder_Click','CopyInstallPrompt_Click','CopyMcp_Click','CopyPrompt_Click')
                LibraryCompact = @('Inspect','ArchiveExpired','PruneOrphans','Vacuum')
                AutomationFiles = @('Prepare','PrepareLyrics','Swap','Recover','RetryCleanup')
                PendingMetadataWrite = @('get_PreserveFileFields','set_PreserveFileFields')
                MusicDatabaseService = @('RestoreFileTags','SaveDetailsFieldsAsync','CommitDetailsCoreAsync','QueueMetadataWriteAsync','WritePendingMetadataAsync')
                MusicMetadataEditorViewModel = @('AcceptSaved','ApplyReloaded')
                MusicDetailsEditorViewModel = @('get_CliEnrichmentNotice','get_HasCliEnrichmentNotice')
                LyricsEditorViewModel = @('get_OriginalSourceNotice','get_TranslationSourceNotice','get_PronunciationSourceNotice','ShareDraftWith')
                LyricsEditorCoordinator = @('ResolveLoadAsync','ClassifyDraftChanges','BuildSaveDocument')
                LibraryEnrichmentReader = @('ReadSummaryAsync')
                LyricsRefreshService = @('ResolveAcceptedTranslationAsync')
                AlbumDetailsViewModel = @('MembersCurrent')
                LibraryAutomationHost = @('ConfigureAsync','StopAsync','ServeAsync','RunBatchAsync','RunCompactAsync','RunSettingsAsync','RunPlaylistsAsync','RunPlaybackAsync','RunSnapshotAsync','RunCollectionAsync','RunExtensionAsync','RunSmartRulesAsync','PublishSmartAsync','RunShadersAsync','RunMaintenanceAsync')
                PlaylistAutomationService = @('ExecuteAsync')
                PlaybackAutomationService = @('ExecuteAsync','ExecuteControlAsync')
                PlaybackCommands = @('TryControlAsync')
                PlaybackCoordinator = @('CompleteLocalPause','ResumeAfterStop')
                IpcService = @('ResumeAsync')
                ComboBoxNMenuFlyoutStyle = @('InitializeComponent','AcceleratorTextLoaded')
                StatsQueries = @('Execute')
                AutomationCollectionQueries = @('Execute')
                AutomationCommands = @('Describe','Discover')
                FavoritesAutomationService = @('ExecuteAsync')
                VersionsAutomationService = @('PublishAsync')
                AutomationPlaylistEdits = @('Execute','Revision')
                AutomationFavoriteEdits = @('Execute','Revision')
                CollectionEdits = @('ExecuteAsync')
                AutomationContext = @('ReadAsync','WriteAsync','ExecuteAsync')
                DiscoveryActions = @('ExecuteAsync')
                DiscoverPage = @('InitializeComponent','DiscoverSearchBox_QuerySubmitted','DiscoverSearchBox_SuggestionChosen')
                DiscoverViewModel = @('get_ToggleLayoutCommand','get_DisableLayoutsCommand','get_SearchCommand',
                    'get_OpenAlbumCommand','get_CanUseLayout','get_IsLayoutActive','get_ShowLayoutWarning','get_DefaultSearchGroups',
                    'get_QualityOptions','get_SelectedQuality','set_SelectedQuality')
                DiscoverItemViewModel = @('get_PrimaryActionCommand','get_PlayNextCommand','get_AddToPlaylistCommand',
                    'get_ToggleFavoriteOrPinCommand','get_PreviewMusic','FavoriteGlyph','FavoriteActionLabel')
                DiscoverPresenter = @('SelectLayout','Map')
                DiscoverActions = @('BuildSelection','PlayAsync','Accepts')
                DiscoverLayoutSettings = @('IsEnabled','SetEnabled','SetGlobal')
                DiscoverLayoutCompiler = @('Compile')
                DiscoverLayoutView = @('InitializeComponent','Preview','Render','Clear')
                DiscoverPreviewRow = @('get_Item','get_Size','Actions')
                MusicActionService = @('ToggleAsync','AddToPlaylistAsync','SetPinnedAsync','SetFavoriteAsync')
                MusicActionUiService = @('get_RetryCommand','AddToPlaylistAsync','get_Message')
                MusicActionProjection = @('AttachAsync','Detach')
                MusicIdentityResolver = @('ResolveManyAsync','CaptureStamp')
                SmartActions = @('ExecuteAsync')
                LyricActions = @('Describe')
                ControlAutomationService = @('ExecuteAsync')
                SavedSettings = @('Execute')
                SavedShaders = @('Execute')
                CatalogActions = @('ExecuteAsync')
                ArtActions = @('ExecuteAsync')
                MaintenanceQueries = @('ExecuteAsync')
                ManagedBackups = @('RunAsync','List')
                JobActions = @('ExecuteAsync','StepAsync','AcceptAsync','ExecuteWorkAsync')
                TransferActions = @('ExecuteAsync','StepAsync')
                HeadlessAutomation = @('RunAsync','ExecuteAsync','ServeScanControlsAsync')
                ScanActions = @('ExecuteAsync','StepAsync','RetryAsync')
                RemoteAutomation = @('ExecuteAsync','PlaylistsAsync','StepAsync')
                ShadersAutomationService = @('ExecuteAsync')
                MaintenanceAutomationService = @('ExecuteAsync')
                MusicSourcePluginService = @('StartAsync','RefreshAsync','OpenPluginsFolderAsync','ShutdownAsync','WaitForInitialScanAsync')
                SourceConfigFieldTemplateSelector = @('SelectTemplateCore')
                SourceConfigFieldItemViewModel = @('get_TextValue','set_TextValue','get_BoolValue','set_BoolValue','get_NumberValue','set_NumberValue','get_SelectedChoice','set_SelectedChoice','get_IsVisible')
                JintPluginRuntimePool = @('InvokeRawJsonAsync','InvalidatePlugin','Dispose')
                HostHttpProxy = @('SendPluginApiRequestAsync','OpenMediaAsync')
                WebDavConnectionViewModel = @('get_PluginFields','get_IsPlugin','get_HasPluginPermissions','TryPreparePluginSave',
                    'get_ShowAccountConfirmation','get_ConfirmSameAccount','set_ConfirmSameAccount')
                SavedOnlineQueueItem = @('get_SourceIdentity','set_SourceIdentity')
                OnlineTrackAuthorization = @('Matches')
                OnlinePlaybackResolver = @('OpenEphemeralAsync')
                WebDavSourcesViewModel = @('get_PluginDiagnosticMessage','TryQueuePluginSourceSave')
            }
            foreach ($handle in $reader.TypeDefinitions) {
                $type = $reader.GetTypeDefinition($handle)
                $name = $reader.GetString($type.Name)
                if ($name -in 'LibraryMsixHost','LibraryScaleFixture') { throw "Test driver included in normal package $name" }
                if (-not $required.ContainsKey($name)) { continue }
                $methods = @($type.GetMethods() | ForEach-Object { $reader.GetString($reader.GetMethodDefinition($_).Name) })
                foreach ($method in $required[$name]) {
                    if ($methods -notcontains $method) { throw "Missing trimmed method $name.$method" }
                }
                $required.Remove($name)
            }
            if ($required.Count) { throw "Missing trimmed types $($required.Keys)" }
            Write-Host 'PASS trimmed library access bindings, grant expiry and batch host'
            Write-Host 'PASS AMD64 ReadyToRun signature, discovery view models, layout commands and music actions'
        }
        finally { $pe.Dispose() }
    }
    finally { $stream.Dispose() }
    & (Join-Path $repo '_tools/DiscoverUiRegression/PublishedViews.ps1') -Published $publish
    $songVersion = Join-Path $repo '_tools/SongVersionRegression/SongVersionRegression.csproj'
    if ($Check -eq 'Publish') { Build-Regression $songVersion }
    Run-Regression $songVersion @('--verify-publish', $application)

    $sdk = (& $dotnet --version | Select-Object -Last 1).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the .NET SDK version.' }
    $compiler = Join-Path (Split-Path $dotnet) "sdk/$sdk/Roslyn/bincore/csc.dll"
    $probe = Join-Path $publish 'PublishedLibraryMigration.dll'
    $compilerArgs = @('/nologo', '/noconfig', '/nostdlib+', '/nullable:enable', '/target:exe', "/out:$probe")
    # Compile the independent probe against the publish's own dependencies.
    foreach ($binary in Get-ChildItem -LiteralPath $publish -File -Filter '*.dll') {
        if ($binary.Name -notmatch '^(System.*|SQLite-net)\.dll$') { continue }
        try { [void][Reflection.AssemblyName]::GetAssemblyName($binary.FullName) }
        catch [BadImageFormatException] { continue }
        $compilerArgs += "/reference:$($binary.FullName)"
    }
    $compilerArgs += Join-Path $PSScriptRoot 'PublishedLibraryMigration.cs'
    Invoke-DotNet $compiler @compilerArgs

    $migrationSource = Get-Content -LiteralPath (Join-Path $repo 'Services/LibraryDatabaseMigration.cs') -Raw
    if ($migrationSource -notmatch '(?m)^\s*internal\s+const\s+int\s+CurrentVersion\s*=\s*(\d+)\s*;') { throw 'Could not read the production database generation.' }
    $generation = $Matches[1]
    Invoke-DotNet exec --runtimeconfig (Join-Path $publish 'Sincerus.runtimeconfig.json') `
        --depsfile (Join-Path $publish 'Sincerus.deps.json') $probe (Join-Path $scratch 'fixture') $generation

    $cli = Join-Path $scratch 'native-cli'
    Invoke-DotNet publish (Join-Path $repo 'External/Sincerus.Cli/Sincerus.Cli.csproj') -c Release -r win-x64 `
        '-p:LibraryProbeHarness=true' --artifacts-path (Join-Path $scratch 'probe-build') -o $cli @buildOptions @restore
    & (Join-Path $PSScriptRoot 'Handoff.ps1') -Fixture (Join-Path $scratch 'fixture') -Publish $publish `
        -Cli (Join-Path $cli 'Sincerus.Cli.exe') -Generation $generation
}

Push-Location -LiteralPath $scratch
try {
    $env:NUGET_SCRATCH = (Join-Path $scratch 'nuget-scratch')
    $env:TEMP = [IO.Directory]::CreateDirectory((Join-Path $scratch 'temp')).FullName
    $env:TMP = $env:TEMP
    if ($DownloadCsWinRT -and $Check -ne 'RepeatScan') {
        $CsWinRTSource = [IO.Directory]::CreateDirectory((Join-Path $scratch 'nuget')).FullName
        $fileName = 'Microsoft.Windows.CsWinRT.2.3.2-prerelease.261026.1-nogcpressure.nupkg'
        $asset = Join-Path $CsWinRTSource $fileName
        Invoke-WebRequest -Uri "https://github.com/Johnwikix/CsWinRT/releases/download/2.3.2-prerelease.261026.1/$fileName" -OutFile $asset -TimeoutSec 120
        if ((Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash -ne '94C0F8B16224D2964B243630DE00221B70ABF38F570AAB687AB58C4EEF950B05') {
            throw "SHA256 mismatch for $fileName."
        }
    }
    if ($CsWinRTSource) {
        # A relative source is relative to the caller, as for ordinary PowerShell arguments.
        $source = [IO.Path]::GetFullPath($CsWinRTSource, $caller)
        $restore += "-p:RestoreAdditionalProjectSources=$((Resolve-Path -LiteralPath $source).ProviderPath)"
    }

    if ($Check -in 'All', 'Source') {
        & (Join-Path $PSScriptRoot 'UiResources.ps1') -Repo $repo
        $projects = @(Get-RegressionProjects)
        if ($projects.Count -eq 0) { throw 'No migration regression projects discovered.' }
        # FolderScanRegression seeks these checked-in native test inputs relative to its isolated working directory.
        $native = [IO.Directory]::CreateDirectory((Join-Path $scratch 'Libraries/FFmpeg/x64')).FullName
        Get-ChildItem -LiteralPath (Join-Path $repo 'Libraries/FFmpeg/x64') -File -Filter '*.dll' |
            Copy-Item -Destination $native
        $fixtures = [IO.Directory]::CreateDirectory((Join-Path $scratch '_tools')).FullName
        Copy-Item -LiteralPath (Join-Path $repo '_tools/test_tone.wav') -Destination $fixtures
        foreach ($project in $projects) {
            switch ([IO.Path]::GetFileNameWithoutExtension($project)) {
                'WebDavSaveUiRegression' {
                    # This mode compiles the linked migration sources. Running it needs a desktop and credential vault.
                    Build-Regression $project @('-p:LiveCatalogService=true')
                }
                'FeiNiuSyncRegression' {
                    Build-Regression $project
                    Run-Regression $project @($scratch)
                    Run-Regression $project @('--favorite-m3u8', $scratch)
                }
                default {
                    Build-Regression $project
                    Run-Regression $project
                }
            }
        }
    }

    if ($Check -in 'All', 'RepeatScan') {
        $folderScan = Join-Path $repo '_tools/FolderScanRegression/FolderScanRegression.csproj'
        $catalog = Join-Path $repo '_tools/RemoteCatalogRegression/RemoteCatalogRegression.csproj'
        if ($Check -eq 'RepeatScan') {
            Build-Regression $folderScan
            Build-Regression $catalog
        }
        Run-Regression $folderScan @('--library-storage-gate') 'LIBRARY_STORAGE_GATE_JSON '
        Run-Regression $catalog @('catalog-storage-gate') 'REMOTE_CATALOG_STORAGE_GATE_JSON '
    }

    if ($Check -in 'All', 'Publish') { Run-PublishedMigration }
    if ($DiscoverUiEvidence) {
        & (Join-Path $repo '_tools/DiscoverUiRegression/Run.ps1') -Published (Join-Path $scratch 'published') `
            -ScratchRoot $scratch -Evidence $DiscoverUiEvidence -RestoreArguments $restore -Phase $DiscoverUiStage
    }
}
finally {
    $env:NUGET_SCRATCH = $previousNuGetScratch
    $env:TEMP = $previousTemp
    $env:TMP = $previousTmp
    Pop-Location
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolved -ne $scratch -or [IO.Path]::GetDirectoryName($resolved) -ne $artifactParent -or
        (Get-Item -LiteralPath $resolved).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unsafe migration scratch directory $resolved."
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
