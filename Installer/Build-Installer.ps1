param(
    [Parameter(Mandatory)]
    [string] $NsisCompiler,
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../../dist'),
    [string] $RuntimeVersion = '8.0.34'
)

$ErrorActionPreference = 'Stop'
# [IO.Path]::GetRelativePath no existe en Windows PowerShell 5.1
function Get-RelativePath([string] $Base, [string] $Path) {
    if ($Path.StartsWith($Base, [StringComparison]::OrdinalIgnoreCase)) {
        return $Path.Substring($Base.Length).TrimStart('\', '/')
    }
    return $Path
}
$compiler = (Resolve-Path -LiteralPath $NsisCompiler).ProviderPath
$project = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../XuperApp/XuperApp.csproj')).ProviderPath
$nsisScript = Join-Path $PSScriptRoot 'XuperSetup.nsi'
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$buildRoot = (New-Item -ItemType Directory -Path (Join-Path $tempRoot "XuperInstaller-$([guid]::NewGuid())")).FullName
$publish = Join-Path $buildRoot 'publish'
$payload = (New-Item -ItemType Directory -Path (Join-Path $buildRoot 'payload')).FullName

try {
    & dotnet publish $project -c Release -r win-x64 --self-contained true "-p:RuntimeFrameworkVersion=$RuntimeVersion" -o $publish
    if ($LASTEXITCODE -ne 0) { throw 'Falló la publicación de Xuper.' }

    $rootFiles = @('XuperApp.exe', 'XuperApp.deps.json', 'XuperApp.runtimeconfig.json', 'public_tv.json')
    foreach ($name in $rootFiles) {
        Copy-Item -LiteralPath (Join-Path $publish $name) -Destination $payload
    }
    Get-ChildItem -LiteralPath $publish -File -Filter '*.dll' | Copy-Item -Destination $payload
    foreach ($directory in Get-ChildItem -LiteralPath $publish -Directory) {
        $satellites = @(Get-ChildItem -LiteralPath $directory.FullName -File -Filter '*.resources.dll')
        if (!$satellites.Count) { continue }
        $locale = New-Item -ItemType Directory -Path (Join-Path $payload $directory.Name)
        $satellites | Copy-Item -Destination $locale.FullName
    }

    $vlcPath = Join-Path $publish 'libvlc/win-x64'
    $vlcTarget = New-Item -ItemType Directory -Path (Join-Path $payload 'libvlc/win-x64')
    foreach ($file in Get-ChildItem -LiteralPath $vlcPath -File -Recurse) {
        if ($file.Extension -in @('.lib', '.pdb')) { continue }
        $relative = Get-RelativePath $vlcPath $file.FullName
        $destination = Join-Path $vlcTarget.FullName $relative
        $null = New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }

    $packages = $env:NUGET_PACKAGES
    if (!$packages) { $packages = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
    $licenseDir = (New-Item -ItemType Directory -Path (Join-Path $payload 'licenses')).FullName
    $netLicenseDir = Join-Path $packages "microsoft.netcore.app.runtime.win-x64/$RuntimeVersion"
    $desktopLicenseDir = Join-Path $packages "microsoft.windowsdesktop.app.runtime.win-x64/$RuntimeVersion"
    Copy-Item -LiteralPath (Join-Path $netLicenseDir 'LICENSE.TXT') -Destination (Join-Path $licenseDir 'DotNet-LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $netLicenseDir 'THIRD-PARTY-NOTICES.TXT') -Destination $licenseDir
    Copy-Item -LiteralPath (Join-Path $desktopLicenseDir 'LICENSE') -Destination (Join-Path $licenseDir 'WindowsDesktop-LICENSE.txt')

    [xml] $projectFile = Get-Content -LiteralPath $project -Raw
    $references = $projectFile.Project.ItemGroup.PackageReference
    $vlcVersion = ($references | Where-Object Include -eq 'VideoLAN.LibVLC.Windows').Version
    $sharpVersion = ($references | Where-Object Include -eq 'LibVLCSharp.WPF').Version
    $vlcSource = "https://raw.githubusercontent.com/videolan/vlc/$vlcVersion"
    Invoke-WebRequest -Uri "$vlcSource/COPYING" -OutFile (Join-Path $licenseDir 'VideoLAN-GPL-2.txt')
    Invoke-WebRequest -Uri "$vlcSource/COPYING.LIB" -OutFile (Join-Path $licenseDir 'VideoLAN-LGPL-2.1.txt')
    @"
VideoLAN.LibVLC.Windows $vlcVersion y módulos distribuidos con VLC
https://download.videolan.org/videolan/vlc/$vlcVersion/

LibVLCSharp y LibVLCSharp.WPF $sharpVersion
https://code.videolan.org/videolan/LibVLCSharp

.NET y Windows Desktop Runtime $RuntimeVersion
https://github.com/dotnet/runtime
https://github.com/dotnet/wpf
"@ | Set-Content -LiteralPath (Join-Path $licenseDir 'Fuentes.txt') -Encoding utf8

    $files = @(Get-ChildItem -LiteralPath $payload -File -Recurse)
    $folders = @(Get-ChildItem -LiteralPath $payload -Directory -Recurse)
    $manifest = Join-Path $buildRoot 'Uninstall.nsh'
    $commands = foreach ($file in $files) {
        'Delete "$INSTDIR\{0}"' -f ((Get-RelativePath $payload $file.FullName).Replace('$', '$$'))
    }
    $commands += foreach ($folder in ($folders | Sort-Object { $_.FullName.Length } -Descending)) {
        'RMDir "$INSTDIR\{0}"' -f ((Get-RelativePath $payload $folder.FullName).Replace('$', '$$'))
    }
    Set-Content -LiteralPath $manifest -Value $commands -Encoding UTF8
    $payloadSize = [math]::Ceiling(($files | Measure-Object -Property Length -Sum).Sum / 1KB)
    $package = Join-Path $output 'XuperTV-Instalador-x64.exe'
    & $compiler /V2 "/DPAYLOAD_DIR=$payload" "/DUNINSTALL_MANIFEST=$manifest" "/DPAYLOAD_KIB=$payloadSize" "/DOUTPUT_FILE=$package" $nsisScript
    if ($LASTEXITCODE -ne 0) { throw 'Falló la compilación del instalador.' }
    Get-Item -LiteralPath $package
}
finally {
    $resolved = (Resolve-Path -LiteralPath $buildRoot).ProviderPath
    if ($resolved -eq $buildRoot -and $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
