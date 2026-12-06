param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^\d+\.\d+\.\d+\.\d+$')]
    [string]$Version,
    [string]$CompilerPath,
    [string]$ReferenceDirectory
)

$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$artifacts = Join-Path $repoRoot 'artifacts'
$source = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\bin\Release'
$compressionDll = Join-Path $repoRoot 'Jvedio-WPF\packages\System.IO.Compression.4.3.0\lib\net46\System.IO.Compression.dll'
$pluginAssets = Join-Path $repoRoot 'release-assets\plugins\crawlers'
$busDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Bus2\BusCrawler\bin\Release\BusCrawler.dll'
$dbDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Db2\DbCrawler\bin\Release\DBCrawler.dll'
$libraryDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Library2\LibraryCrawler\bin\Release\LibraryCrawler.dll'
$avmooDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Extra\AvmooCrawler\bin\Release\AvmooCrawler.dll'
$javmenuDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Extra\JavmenuCrawler\bin\Release\JavmenuCrawler.dll'
$minnanoavDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Extra\MinnanoavCrawler\bin\Release\MinnanoavCrawler.dll'
$javdatabaseDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Extra\JavdatabaseCrawler\bin\Release\JavdatabaseCrawler.dll'
$avwikiDll = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Core\Crawler\Extra\AvwikiCrawler\bin\Release\AvwikiCrawler.dll'
$stage = Join-Path $artifacts ('.stage-' + [guid]::NewGuid().ToString('N'))
$package = Join-Path $stage ('Jvedio-' + $Version)
$zip = Join-Path $artifacts ('Jvedio-' + $Version + '.zip')
$exe = Join-Path $artifacts ('Jvedio-' + $Version + '.exe')

function Assert-StagePath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $prefix = [IO.Path]::GetFullPath($stage) + [IO.Path]::DirectorySeparatorChar
    if (-not $full.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Path is outside the temporary package: $full"
    }
}

foreach ($path in @($source, $compressionDll, $pluginAssets, $busDll, $dbDll, $libraryDll, $avmooDll, $javmenuDll, $minnanoavDll, $javdatabaseDll, $avwikiDll)) {
    if (-not (Test-Path -LiteralPath $path)) {
        throw "Required release input is missing: $path"
    }
}

$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $source 'Jvedio.exe')).Version.ToString()
if ($assemblyVersion -ne $Version) {
    throw "Assembly version $assemblyVersion does not match package version $Version"
}

# The main project's dependency builds LibraryCrawler even with the existing CI workflow.
# Keep the packaged plugin's regression checks in the publication path as well.
if (-not $CompilerPath) {
    $taskMSBuildDirectory = Split-Path (Get-Command msbuild -ErrorAction Stop).Source
    $CompilerPath = Join-Path $taskMSBuildDirectory 'Roslyn\csc.exe'
}
if (-not $ReferenceDirectory) {
    $taskCiRefs = Join-Path $repoRoot '.ci\ref\Microsoft.NETFramework.ReferenceAssemblies.net472\build\.NETFramework\v4.7.2'
    $ReferenceDirectory = if (Test-Path -LiteralPath $taskCiRefs) { $taskCiRefs } else {
        Join-Path $repoRoot 'build-output\refasm-net472\build\.NETFramework\v4.7.2'
    }
}
& (Join-Path $PSScriptRoot 'test-library-crawler.ps1') -BuildDirectory $source -PluginPath $libraryDll `
    -CompilerPath $CompilerPath -ReferenceDirectory $ReferenceDirectory

New-Item -ItemType Directory -Path $package -Force | Out-Null
try {
    Get-ChildItem -LiteralPath $source -Force | Copy-Item -Destination $package -Recurse -Force
    Copy-Item -LiteralPath $compressionDll -Destination $package -Force
    Copy-Item -LiteralPath (Join-Path $repoRoot 'release-assets\SuperUpdate.exe') -Destination $package -Force

    foreach ($name in @('app.publish', 'data', 'Temp', 'TEMP', 'plugins')) {
        $target = Join-Path $package $name
        Assert-StagePath $target
        if (Test-Path -LiteralPath $target) {
            Remove-Item -LiteralPath $target -Recurse -Force
        }
    }

    Get-ChildItem -LiteralPath $package -Recurse -File | Where-Object {
        $_.Extension -in @('.pdb', '.xml') -or
        $_.Name -in @('Jvedio.application', 'Jvedio.exe.manifest') -or
        $_.Name -match '^Jvedio\d+(?:\.\d+)?\.exe$'
    } | ForEach-Object {
        Assert-StagePath $_.FullName
        Remove-Item -LiteralPath $_.FullName -Force
    }

    $crawlerDest = Join-Path $package 'plugins\crawlers'
    New-Item -ItemType Directory -Path $crawlerDest -Force | Out-Null
    Get-ChildItem -LiteralPath $pluginAssets -Force |
        Copy-Item -Destination $crawlerDest -Recurse -Force

    $references = Join-Path $repoRoot 'Jvedio-WPF\Jvedio\Reference'
    Copy-Item -LiteralPath (Join-Path $references 'CommonNet.dll') -Destination $crawlerDest -Force
    Copy-Item -LiteralPath (Join-Path $references 'Newtonsoft.Json.dll') -Destination $crawlerDest -Force
    Copy-Item -LiteralPath (Join-Path $references 'HtmlAgilityPack.dll') -Destination $crawlerDest -Force
    Copy-Item -LiteralPath $busDll -Destination (Join-Path $crawlerDest 'bus\BusCrawler.dll') -Force
    Copy-Item -LiteralPath $dbDll -Destination (Join-Path $crawlerDest 'db\DBCrawler.dll') -Force
    Copy-Item -LiteralPath $libraryDll -Destination (Join-Path $crawlerDest 'library\LibraryCrawler.dll') -Force
    Copy-Item -LiteralPath $avmooDll -Destination (Join-Path $crawlerDest 'avmoo\AvmooCrawler.dll') -Force
    Copy-Item -LiteralPath $javmenuDll -Destination (Join-Path $crawlerDest 'javmenu\JavmenuCrawler.dll') -Force
    Copy-Item -LiteralPath $minnanoavDll -Destination (Join-Path $crawlerDest 'minnanoav\MinnanoavCrawler.dll') -Force
    Copy-Item -LiteralPath $javdatabaseDll -Destination (Join-Path $crawlerDest 'javdatabase\JavdatabaseCrawler.dll') -Force
Copy-Item -LiteralPath $avwikiDll -Destination (Join-Path $crawlerDest 'avwiki\AvwikiCrawler.dll') -Force

    # 修复五兜底：各插件目录的依赖解析链不含根目录 Newtonsoft，逐目录补拷
    foreach ($pluginDir in @('bus', 'db', 'avmoo', 'javmenu', 'minnanoav', 'javdatabase')) {
        Copy-Item -LiteralPath (Join-Path $references 'Newtonsoft.Json.dll') `
            -Destination (Join-Path $crawlerDest "$pluginDir\Newtonsoft.Json.dll") -Force
    }

    $required = @(
        'Jvedio.exe', 'Jvedio.exe.config', 'SuperUpdate.exe', 'SuperUtils.dll',
        'SuperControls.Style.dll', 'MediaInfo.dll', 'System.Data.SQLite.dll',
        'System.IO.Compression.dll',
        'x64\SQLite.Interop.dll', 'x86\SQLite.Interop.dll',
        'AvalonEdit\Highlighting\LogRule.xshd',
        'plugins\crawlers\CommonNet.dll', 'plugins\crawlers\HtmlAgilityPack.dll', 'plugins\crawlers\Newtonsoft.Json.dll',
        'plugins\crawlers\bus\main.json', 'plugins\crawlers\bus\BusCrawler.dll',
        'plugins\crawlers\db\main.json', 'plugins\crawlers\db\DBCrawler.dll',
        'plugins\crawlers\fc2\main.json', 'plugins\crawlers\fc2\FC2Crawler.dll',
        'plugins\crawlers\library\main.json', 'plugins\crawlers\library\LibraryCrawler.dll',
        'plugins\crawlers\avmoo\main.json', 'plugins\crawlers\avmoo\AvmooCrawler.dll',
        'plugins\crawlers\javmenu\main.json', 'plugins\crawlers\javmenu\JavmenuCrawler.dll',
        'plugins\crawlers\minnanoav\main.json', 'plugins\crawlers\minnanoav\MinnanoavCrawler.dll',
        'plugins\crawlers\javdatabase\main.json', 'plugins\crawlers\javdatabase\JavdatabaseCrawler.dll',
        'plugins\crawlers\avwiki\main.json', 'plugins\crawlers\avwiki\AvwikiCrawler.dll',
        'plugins\crawlers\bus\Newtonsoft.Json.dll',
        'plugins\crawlers\javdatabase\Newtonsoft.Json.dll',
        'plugins\crawlers\db\Newtonsoft.Json.dll'
    )
    foreach ($relative in $required) {
        $path = Join-Path $package $relative
        if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or
            (Get-Item -LiteralPath $path).Length -eq 0) {
            throw "Release package is missing: $relative"
        }
    }

    Compress-Archive -LiteralPath $package -DestinationPath $zip -CompressionLevel Optimal -Force

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entryNames = @($archive.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
        foreach ($relative in $required) {
            $entry = "Jvedio-$Version/" + $relative.Replace('\', '/')
            if ($entry -notin $entryNames) {
                throw "ZIP verification failed: $entry"
            }
        }
    } finally {
        $archive.Dispose()
    }

    Copy-Item -LiteralPath (Join-Path $package 'Jvedio.exe') -Destination $exe -Force
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $package 'Jvedio.exe') -Algorithm SHA256).Hash) {
        throw 'Standalone EXE differs from the verified ZIP content.'
    }

    Get-Item -LiteralPath $zip, $exe
} finally {
    $stageFull = [IO.Path]::GetFullPath($stage)
    $artifactPrefix = [IO.Path]::GetFullPath($artifacts) + [IO.Path]::DirectorySeparatorChar
    if (-not $stageFull.StartsWith($artifactPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove a directory outside artifacts: $stageFull"
    }
    if (Test-Path -LiteralPath $stageFull) {
        Remove-Item -LiteralPath $stageFull -Recurse -Force
    }
}
