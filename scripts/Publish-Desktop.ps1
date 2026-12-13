[CmdletBinding()]
param(
    [string] $DotNetPath = 'dotnet.exe',
    [string] $OutputDirectory,
    [string] $AppHostPackage,
    [string] $PythonArchive,
    [string] $NuGetSource
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $projectRoot 'outputs\Workmate-Desktop-win-x64-DotNet8'
}
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$parent = Split-Path $destination -Parent
$dotnet = (Get-Command $DotNetPath -CommandType Application).Source
$dotnetRoot = Split-Path $dotnet -Parent
$frameworks = @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App', 'Microsoft.AspNetCore.App')
$version = Get-ChildItem -LiteralPath (Join-Path $dotnetRoot 'shared\Microsoft.NETCore.App') -Directory |
    Where-Object { $_.Name -match '^8\.0\.\d+$' } |
    Sort-Object { [version] $_.Name } -Descending |
    Where-Object {
        $candidate = $_.Name
        (Test-Path -LiteralPath (Join-Path $dotnetRoot "host\fxr\$candidate\hostfxr.dll")) -and
            (@($frameworks | Where-Object {
                -not (Test-Path -LiteralPath (Join-Path $dotnetRoot "shared\$_\$candidate"))
            }).Count -eq 0)
    } | Select-Object -First 1 -ExpandProperty Name
if (-not $version) {
    throw 'The selected Windows x64 .NET SDK must include all three .NET 8 shared frameworks and hostfxr at the same patch version.'
}

# The newer native apphost supports an application-relative runtime path.
# Managed code and all shared frameworks still target .NET 8.
$hostVersion = '10.0.10'
$packageName = "microsoft.netcore.app.host.win-x64.$hostVersion.nupkg"
$packageHash = '39713E65938F3BC8CCEE343DD377E01049844C3484731AB9B29085E650BA19BD'
$cache = Join-Path $projectRoot 'outputs\build-cache'
if (-not $AppHostPackage) {
    New-Item -ItemType Directory -Force -Path $cache | Out-Null
    $AppHostPackage = Join-Path $cache $packageName
    if (-not (Test-Path -LiteralPath $AppHostPackage)) {
        $temporary = $AppHostPackage + '.' + [guid]::NewGuid().ToString('N') + '.part'
        try {
            $url = "https://api.nuget.org/v3-flatcontainer/microsoft.netcore.app.host.win-x64/$hostVersion/$packageName"
            Invoke-WebRequest -Uri $url -OutFile $temporary -UseBasicParsing
            if ((Get-FileHash -LiteralPath $temporary).Hash -ne $packageHash) {
                throw 'The Microsoft apphost package does not match its expected SHA-256.'
            }
            Move-Item -LiteralPath $temporary -Destination $AppHostPackage -Force
        }
        finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
        }
    }
}
if ((Get-FileHash -LiteralPath $AppHostPackage).Hash -ne $packageHash) {
    throw 'The Microsoft apphost package does not match its expected SHA-256.'
}

$pythonVersion = '3.13.13'
$pythonName = "python-$pythonVersion-embed-amd64.zip"
$pythonHash = '8766A8775746235E23CF5AEE5027AB1060BB981D93110577ADCF3508AA0CBD55'
if (-not $PythonArchive) {
    New-Item -ItemType Directory -Force -Path $cache | Out-Null
    $PythonArchive = Join-Path $cache $pythonName
    if (-not (Test-Path -LiteralPath $PythonArchive)) {
        $temporary = $PythonArchive + '.' + [guid]::NewGuid().ToString('N') + '.part'
        try {
            Invoke-WebRequest -Uri "https://www.python.org/ftp/python/$pythonVersion/$pythonName" -OutFile $temporary
            if ((Get-FileHash -LiteralPath $temporary).Hash -ne $pythonHash) {
                throw 'The CPython package does not match its expected SHA-256.'
            }
            Move-Item -LiteralPath $temporary -Destination $PythonArchive -Force
        }
        finally {
            if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
        }
    }
}
if ((Get-FileHash -LiteralPath $PythonArchive).Hash -ne $pythonHash) {
    throw 'The CPython package does not match its expected SHA-256.'
}
$PythonArchive = (Resolve-Path -LiteralPath $PythonArchive).ProviderPath

$cleanupInclude = 'DotNet8\workmate-legacy-cleanup.iss'
if ((Test-Path -LiteralPath $destination) -and
    -not (Test-Path -LiteralPath (Join-Path $destination $cleanupInclude))) {
    throw "Use a new output directory. This path does not contain a previous Workmate split-layout publish: $destination"
}
New-Item -ItemType Directory -Force -Path $parent | Out-Null
$stage = (New-Item -ItemType Directory -Path (Join-Path $parent ('.workmate-publish-' + [guid]::NewGuid().ToString('N')))).FullName
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $template = Join-Path $stage 'apphost.exe'
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $AppHostPackage).Path)
    try {
        $entry = $archive.GetEntry('runtimes/win-x64/native/apphost.exe')
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $template, $false)
    }
    finally { $archive.Dispose() }

    # HostWriter.DotNetSearchOptions binary layout: AppRelative flag, NUL, UTF-8 path, NUL.
    $data = [IO.File]::ReadAllBytes($template)
    $marker = [string]::new([char] 0, 2) + '19ff3e9c3602ae8e841925bb461a0adb064a1f1903667a5e0d87e8f608f425ac'
    $image = [Text.Encoding]::GetEncoding(28591).GetString($data)
    $offset = $image.IndexOf($marker, [StringComparison]::Ordinal)
    if ($offset -lt 0 -or $image.LastIndexOf($marker, [StringComparison]::Ordinal) -ne $offset) {
        throw 'The Microsoft apphost search marker is missing or ambiguous.'
    }
    [Array]::Clear($data, $offset, $marker.Length)
    $data[$offset] = 2
    [Text.Encoding]::UTF8.GetBytes('DotNet8').CopyTo($data, $offset + 2)
    [IO.File]::WriteAllBytes($template, $data)

    $publish = Join-Path $stage 'publish'
    $project = Join-Path $projectRoot 'src\Workmate.App\Workmate.App.csproj'
    $arguments = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false',
        "-p:AppHostSourcePath=$template", "-p:WorkmatePythonArchive=$PythonArchive",
        '-p:DebugType=None', '-p:DebugSymbols=false', '-m:1', '-nr:false',
        '-o', $publish)
    if ($NuGetSource) { $arguments += @('--source', $NuGetSource, '-p:NuGetAudit=false') }
    & $dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "Workmate publish failed ($LASTEXITCODE)." }

    $runtime = Join-Path $publish 'DotNet8'
    $fxr = Join-Path $runtime 'host\fxr'
    New-Item -ItemType Directory -Force -Path $fxr,(Join-Path $runtime 'shared') | Out-Null
    Copy-Item -LiteralPath (Join-Path $dotnetRoot "host\fxr\$version") -Destination $fxr -Recurse
    Copy-Item -LiteralPath $dotnet -Destination (Join-Path $runtime 'dotnet.exe')
    foreach ($notice in @('LICENSE.txt', 'ThirdPartyNotices.txt')) {
        $sourceNotice = Join-Path $dotnetRoot $notice
        if (Test-Path -LiteralPath $sourceNotice) { Copy-Item -LiteralPath $sourceNotice -Destination $runtime }
    }

    $legacy = @('hostfxr.dll')
    foreach ($framework in $frameworks) {
        $source = Join-Path $dotnetRoot "shared\$framework\$version"
        $target = New-Item -ItemType Directory -Force -Path (Join-Path $runtime "shared\$framework")
        Copy-Item -LiteralPath $source -Destination $target.FullName -Recurse
        $legacy += Get-ChildItem -LiteralPath $source -File -Recurse |
            Where-Object { $_.Extension -eq '.dll' -or $_.Name -match '\.(deps|runtimeconfig)\.json$' } |
            ForEach-Object { $_.FullName.Substring($source.Length + 1) }
    }
    # The installer calls this list only after the new files have been installed.
    $cleanup = $legacy | Sort-Object -Unique |
        Where-Object { -not (Test-Path -LiteralPath (Join-Path $publish $_)) } |
        ForEach-Object { "  RemoveLegacyRuntimeFile('$($_.Replace("'", "''"))');" }
    $cleanup | Set-Content -LiteralPath (Join-Path $publish $cleanupInclude) -Encoding ascii

    $previous = $null
    if (Test-Path -LiteralPath $destination) {
        $previous = $destination + '.previous-' + [guid]::NewGuid().ToString('N')
        [IO.Directory]::Move($destination, $previous)
    }
    try { [IO.Directory]::Move($publish, $destination) }
    catch {
        if ($previous) { [IO.Directory]::Move($previous, $destination) }
        throw
    }
    if ($previous) { Write-Output "Previous publish preserved at: $previous" }
    Write-Output "Workmate: $destination"
    Write-Output "Private .NET runtime: $version"
}
finally {
    # This directory was created under the output parent for this invocation.
    if ((Split-Path $stage -Parent) -eq $parent -and (Split-Path $stage -Leaf) -like '.workmate-publish-*') {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
