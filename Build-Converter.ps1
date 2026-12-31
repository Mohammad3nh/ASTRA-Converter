# Windows desktop build. Local dependency directories are never committed.
[CmdletBinding()]
param(
    [string]$ToolkitDir = "$PSScriptRoot\deps\illusion",
    [string]$CodeWalkerDir = "$PSScriptRoot\deps\codewalker",
    [string]$VcBuildDir,
    [switch]$CompileOnly,
    [switch]$Library,
    [int]$MaxErrors = 80
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$srcDir = Join-Path $root 'src'
$objDir = Join-Path $root 'obj'
$appDir = Join-Path $root 'app'
$asmName = 'ASTRA-Converter'
$toolkit = (Resolve-Path -LiteralPath $ToolkitDir).Path
$cwbin = (Resolve-Path -LiteralPath $CodeWalkerDir).Path
$managedRefs = @(
    'Illusion.Assets.dll','Illusion.Formats.dll','Illusion.Domain.dll','Illusion.Bridge.dll',
    'CodeWalker.Core.dll','SharpDX.dll','SharpDX.Mathematics.dll'
)
foreach ($name in $managedRefs + 'Mafia.Formats.dll') {
    $dir = if ($name -match '^(Mafia|Illusion)\.') { $toolkit } else { $cwbin }
    if (-not (Test-Path -LiteralPath (Join-Path $dir $name) -PathType Leaf)) {
        throw "Missing $name in $dir. See README.md for dependency versions."
    }
}
[void][IO.Directory]::CreateDirectory($objDir)

# ---------- 1. Build Native Runtime Components (x86 dinput8.dll & x64 Bc7Reader.dll) ----------
$vcAuxCandidates = @(
    $VcBuildDir,
    'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\VC\Auxiliary\Build',
    'C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build',
    'C:\Program Files\Microsoft Visual Studio\2022\Community\VC\Auxiliary\Build'
)
$vcAux = $vcAuxCandidates | Where-Object { $_ -and (Test-Path (Join-Path $_ 'vcvars32.bat')) -and (Test-Path (Join-Path $_ 'vcvars64.bat')) } | Select-Object -First 1

if (-not $Library -and -not $vcAux) { throw 'Install MSVC x86/x64 tools or supply -VcBuildDir.' }
if (-not $Library) {
    $vcvars32 = Join-Path $vcAux 'vcvars32.bat'
    $vcvars64 = Join-Path $vcAux 'vcvars64.bat'

    # 32-bit dinput8.dll
    $srcDinputCpp = Join-Path $srcDir 'Runtime\dinput8_proxy.cpp'
    $srcDinputDef = Join-Path $srcDir 'Runtime\dinput8.def'
    $outDinputDll = Join-Path $objDir 'dinput8.dll'
    if ((-not (Test-Path $outDinputDll)) -or (Get-Item $srcDinputCpp,$srcDinputDef | Where-Object { $_.LastWriteTimeUtc -gt (Get-Item $outDinputDll).LastWriteTimeUtc })) {
        Write-Output 'Compiling 32-bit x86 obj\dinput8.dll...'
        $tmpObj = Join-Path $objDir 'dinput8_proxy.obj'
        $tmpLib = Join-Path $objDir 'dinput8_proxy.lib'
        $tmpExp = Join-Path $objDir 'dinput8_proxy.exp'
        $cmd32 = 'call "{0}" >nul && cl.exe /nologo /W4 /WX /O2 /MT /EHsc /LD /std:c++17 /Fo:"{1}" /Fe:"{2}" "{3}" /link /DEF:"{4}" /IMPLIB:"{5}" user32.lib shell32.lib' -f $vcvars32, $tmpObj, $outDinputDll, $srcDinputCpp, $srcDinputDef, $tmpLib
        & cmd.exe /d /c $cmd32
        if ($LASTEXITCODE -ne 0) { throw "MSVC x86 dinput8.dll build failed ($LASTEXITCODE)" }
        Remove-Item $tmpObj, $tmpLib, $tmpExp -Force -ErrorAction SilentlyContinue
    }

    # 64-bit Bc7Reader.dll
    $srcBc7Cpp = Join-Path $srcDir 'Runtime\Bc7Reader.cpp'
    $outBc7Dll = Join-Path $objDir 'Bc7Reader.dll'
    if ((Test-Path $vcvars64) -and ((-not (Test-Path $outBc7Dll)) -or ((Get-Item $srcBc7Cpp).LastWriteTimeUtc -gt (Get-Item $outBc7Dll).LastWriteTimeUtc))) {
        Write-Output 'Compiling 64-bit x64 obj\Bc7Reader.dll...'
        $tmpObj64 = Join-Path $objDir 'Bc7Reader.obj'
        $tmpLib64 = Join-Path $objDir 'Bc7Reader.lib'
        $tmpExp64 = Join-Path $objDir 'Bc7Reader.exp'
        $cmd64 = 'call "{0}" >nul && cl.exe /nologo /O2 /MT /EHsc /LD /std:c++17 /Fo:"{1}" /Fe:"{2}" "{3}" /link /IMPLIB:"{4}" d3d11.lib d3dcompiler.lib' -f $vcvars64, $tmpObj64, $outBc7Dll, $srcBc7Cpp, $tmpLib64
        & cmd.exe /d /c $cmd64
        if ($LASTEXITCODE -ne 0) { throw "MSVC x64 Bc7Reader.dll build failed ($LASTEXITCODE)" }
        Remove-Item $tmpObj64, $tmpLib64, $tmpExp64 -Force -ErrorAction SilentlyContinue
    }
}

# Build a standard framework-dependent .NET desktop application.
if (-not ($CompileOnly -or $Library)) {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'The desktop build requires the .NET 11 SDK. See README.md for compile-only mode.'
    }
    & dotnet publish (Join-Path $root 'ASTRA-Converter.csproj') -c Release -r win-x64 --self-contained false -o $appDir "-p:ToolkitDir=$toolkit" "-p:CodeWalkerDir=$cwbin"
    if ($LASTEXITCODE -ne 0) { throw 'Desktop publish failed.' }
    $vcvars64 = Join-Path $vcAux 'vcvars64.bat'
    $srcLauncher = Join-Path $srcDir 'Runtime\Launcher.cpp'
    $rootExe = Join-Path $root "$asmName.exe"
    if (Test-Path $vcvars64) {
        $tmpLObj = Join-Path $objDir 'Launcher.obj'
        $cmdLaunch = 'call "{0}" >nul && cl.exe /nologo /O2 /MT /EHsc /std:c++17 /Fo:"{1}" /Fe:"{2}" "{3}" /link /SUBSYSTEM:WINDOWS user32.lib' -f $vcvars64, $tmpLObj, $rootExe, $srcLauncher
        & cmd.exe /d /c $cmdLaunch
        if ($LASTEXITCODE -ne 0) { throw "Root launcher build failed ($LASTEXITCODE)" }
        Remove-Item $tmpLObj -Force -ErrorAction SilentlyContinue
        Write-Output "Built root launcher $rootExe ($((Get-Item $rootExe).Length) bytes)"
    }
    return
}

# Compile-only path using Roslyn bundled with PowerShell 7.7 for Windows.
$pwshDir = $PSHOME
$rtDir = [IO.Path]::GetDirectoryName([object].Assembly.Location)
if (-not (Test-Path (Join-Path $rtDir 'PresentationFramework.dll'))) {
    throw 'Compile-only mode requires PowerShell with the WPF runtime included.'
}
[void][Reflection.Assembly]::LoadFrom((Join-Path $pwshDir 'Microsoft.CodeAnalysis.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $pwshDir 'Microsoft.CodeAnalysis.CSharp.dll'))

function Test-Managed([string]$p) {
    try { $fs = [IO.File]::OpenRead($p); try { $pe = [Reflection.PortableExecutable.PEReader]::new($fs); return $pe.HasMetadata } finally { $fs.Dispose() } } catch { return $false }
}

$skip = '^(Microsoft\.PowerShell|System\.Management\.Automation|Microsoft\.Management|Microsoft\.CodeAnalysis|Microsoft\.WSMan|Microsoft\.ApplicationInsights|pwsh)'

$refPaths = [Collections.Generic.List[string]]::new()
foreach ($f in Get-ChildItem $rtDir -Filter *.dll -File) {
    if ($f.Name -notmatch $skip -and (Test-Managed $f.FullName)) { $refPaths.Add($f.FullName) }
}
foreach ($d in @($toolkit, $cwbin)) {
    foreach ($f in Get-ChildItem $d -Filter *.dll -File) {
        if ($f.Name -notin $managedRefs) { continue }
        if (Test-Managed $f.FullName) { $refPaths.Add($f.FullName) }
    }
}

$sources = Get-ChildItem $srcDir -Recurse -Filter *.cs -File
if ($Library) { $sources = $sources | Where-Object { $_.FullName -notmatch '\\(App|Gui)\\' -and $_.Name -ne 'Program.cs' } }
$parseOpts = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::new([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::Preview)
$trees = foreach ($s in $sources) {
    [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($s.FullName), $parseOpts, $s.FullName, [Text.Encoding]::UTF8)
}
$globalSrc = "global using System; global using System.IO; global using System.Linq; global using System.Collections.Generic; global using System.Threading; global using System.Threading.Tasks;"
$trees = @($trees) + [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($globalSrc, $parseOpts, 'GlobalUsings.g.cs', [Text.Encoding]::UTF8)

$refs = foreach ($r in $refPaths) { [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile($r) }
$kind = if ($Library) { [Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary } else { [Microsoft.CodeAnalysis.OutputKind]::WindowsApplication }
$opts = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new($kind)
$opts = $opts.WithOptimizationLevel([Microsoft.CodeAnalysis.OptimizationLevel]::Release).WithAllowUnsafe($true).WithPlatform([Microsoft.CodeAnalysis.Platform]::X64).WithNullableContextOptions([Microsoft.CodeAnalysis.NullableContextOptions]::Disable)
$comp = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($asmName, [Microsoft.CodeAnalysis.SyntaxTree[]]$trees, [Microsoft.CodeAnalysis.MetadataReference[]]$refs, $opts)

$dllOut = Join-Path $objDir "$asmName.dll"
$fs = [IO.File]::Create($dllOut)
try { $res = $comp.Emit($fs) } finally { $fs.Dispose() }
$errs = @($res.Diagnostics | Where-Object { $_.Severity -eq [Microsoft.CodeAnalysis.DiagnosticSeverity]::Error })
if (-not $res.Success) {
    Write-Output "BUILD FAILED: $($errs.Count) error(s)"
    $errs | Select-Object -First $MaxErrors | ForEach-Object {
        $ls = $_.Location.GetLineSpan()
        '{0}({1}): {2} {3}' -f [IO.Path]::GetFileName($ls.Path), ($ls.StartLinePosition.Line + 1), $_.Id, $_.GetMessage()
    }
    exit 1
}
Write-Output "Compiled $dllOut ($((Get-Item $dllOut).Length) bytes)"
