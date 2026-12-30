# Offline regression suite. No running IDE, solution or installed DSH required.
# .\tests\run-tests.ps1 [-VsInstallRoot <Visual Studio directory>] [-Minute] [-MixedGate]
# Only -MixedGate needs an installed DSH runtime and the v0.2.2 Git tag.
[CmdletBinding()]
param([string]$VsInstallRoot, [switch]$Minute, [switch]$MixedGate)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
if (-not $VsInstallRoot) {
    $VsInstallRoot = & $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild Microsoft.VisualStudio.Component.CoreEditor -property installationPath
    if ($LASTEXITCODE -ne 0 -or -not $VsInstallRoot) { throw 'Visual Studio not found. Specify -VsInstallRoot.' }
}
$vs = (Get-Item -LiteralPath $VsInstallRoot).FullName.TrimEnd('\')
$compiler = Join-Path $vs 'MSBuild\Current\Bin\Roslyn\csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw "Compiler missing at $compiler" }
$node = (Get-Command node.exe -CommandType Application | Select-Object -First 1).Source

function Invoke-TestProgram([string]$Program, [string[]]$Arguments, [switch]$Summary) {
    $lines = & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        $lines
        throw "$Program failed with exit code $LASTEXITCODE."
    }
    if ($Summary) { $lines | Select-Object -Last 1 } else { $lines }
}

function Invoke-CSharpTest([string]$Name, [string[]]$Sources, [string[]]$Options = @()) {
    $exe = Join-Path $work "$Name.exe"
    $flags = @('/nologo', '/langversion:latest', '/codepage:65001', '/r:System.Web.Extensions.dll', "/out:$exe")
    Invoke-TestProgram $compiler ($flags + "tests\$Name.cs" + $Sources)
    Invoke-TestProgram $exe $Options -Summary:($Name -eq 'LauncherTests')
}

$artifacts = [IO.Directory]::CreateDirectory((Join-Path $root 'artifacts'))
if ($artifacts.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Expected a local artifacts directory.' }
$work = Join-Path $artifacts.FullName ('regression-' + [guid]::NewGuid().ToString('N'))
$oldTemp, $oldTmp = $env:TEMP, $env:TMP
$created = $false
Push-Location -LiteralPath $root
try {
    New-Item -ItemType Directory -Path $work | Out-Null
    $created = $true
    $env:TEMP = $env:TMP = $work
    Write-Host "Testing with $vs"
    Invoke-TestProgram $node @('tests\plugin-rebuild.test.mjs') -Summary
    Invoke-TestProgram $node @('--check', 'tests\mcp-sdk-test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\search-vs.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\editor-vs.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\dsh-mixed.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\cpp-vs.test.mjs')
    Write-Host 'Node integration scripts passed syntax checks.'

    $setup = 'src\DeepSeekHarness.Setup'
    $source = 'src\DeepSeekHarness.VS'
    $bridge = 'src\DeepSeekHarness.Bridge'
    if ($MixedGate) {
        $oldDshRoot = $env:DSH_TEST_ROOT
        try {
            if (-not $env:DSH_TEST_ROOT) {
                $shim = (Get-Command dsh.cmd -CommandType Application | Select-Object -First 1).Source
                $env:DSH_TEST_ROOT = Join-Path (Split-Path -Parent $shim) 'node_modules\@deepseek-ai\dsh'
            }
            if (-not (Test-Path -LiteralPath "$env:DSH_TEST_ROOT\lib\profile-boot.js")) {
                throw 'Set DSH_TEST_ROOT to the installed @deepseek-ai/dsh package directory.'
            }
            $harness = Join-Path $work 'BridgeHarness.exe'
            $files = @(Get-ChildItem -Path "$bridge\*.cs" | ForEach-Object { $_.FullName })
            Invoke-TestProgram $compiler (@('/nologo', '/langversion:latest', '/codepage:65001',
                '/r:System.Web.Extensions.dll', "/out:$harness", 'tests\BridgeHarness.cs') + $files)
            foreach ($case in 'current', 'standard', 'legacy', 'legacy-first', 'legacy-last', 'two-current', 'aliased-current') {
                Invoke-TestProgram $node @('tests\dsh-mixed.test.mjs', $harness, $case)
            }
        }
        finally { $env:DSH_TEST_ROOT = $oldDshRoot }
    }
    Invoke-CSharpTest LauncherTests @("$setup\BridgeInstaller.cs", "$setup\DshLocator.cs")
    Invoke-CSharpTest IdeReportsTests "$source\IdeReports.cs"
    Invoke-CSharpTest EditorReportsTests "$source\EditorReports.cs"
    $testWindow = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\TestWindow\Microsoft.VisualStudio.TestWindow.Interfaces.dll'
    Invoke-CSharpTest ExplorerReportsTests @("$source\ExplorerReports.cs", "/r:$testWindow") $testWindow
    Invoke-CSharpTest SearchReportsTests "$source\SearchReports.cs"
    Invoke-CSharpTest OutputReportsTests "$source\OutputReports.cs"
    Invoke-CSharpTest BuildReportsTests @("$source\BuildReports.cs", "$source\IdeReports.cs")
    Invoke-CSharpTest TestReportsTests @("$source\TestRunner.cs", "$source\TestProcess.cs",
        "$source\TestReports.cs", "$source\JobQueue.cs", '/r:System.Xml.Linq.dll')
    $options = if ($Minute) { '--minute' }
    Invoke-CSharpTest JobQueueTests @("$source\JobQueue.cs", "$bridge\IIdeTool.cs",
        "$bridge\JsonRpc.cs", "$bridge\McpEndpoint.cs") $options

    $ide = Join-Path $vs 'Common7\IDE'
    # The selected SDK and the optional C++ COM metadata can come from different installations.
    $cppRoot = if (Test-Path -LiteralPath $vswhere -PathType Leaf) {
        $path = & $vswhere -latest -prerelease -products '*' -requires Microsoft.VisualStudio.Component.VC.CoreIde -property installationPath
        if ($LASTEXITCODE -ne 0) { throw "C++ IDE detection failed with exit code $LASTEXITCODE." }
        $path
    }
    if ($cppRoot) {
        $cpp = Join-Path $cppRoot 'Common7\IDE'
        Invoke-CSharpTest CppReferencesTests @("$source\CppReferences.cs", "$source\SearchReports.cs",
            "/r:$ide\PublicAssemblies\Microsoft.VisualStudio.Interop.dll",
            "/r:$ide\PublicAssemblies\Microsoft.VisualStudio.Shell.Framework.dll",
            "/r:$ide\PublicAssemblies\Microsoft.VisualStudio.Shell.15.0.dll",
            "/link:$cpp\PrivateAssemblies\Microsoft.VisualStudio.CppSvc.Internal.dll",
            "/link:$cpp\PrivateAssemblies\Microsoft.VisualStudio.CodeStore.Internal.dll",
            "/link:$cpp\PublicAssemblies\Microsoft.VisualStudio.VC.Interfaces.dll")
    }
    else {
        Write-Warning 'Skipping CppReferencesTests. No VS installation with VC.CoreIde was detected by vswhere.'
    }

    $roslyn = Join-Path $ide 'CommonExtensions\Microsoft\VBCSharp\LanguageServices'
    Invoke-CSharpTest DocumentOutlineTests @("$source\DocumentOutline.cs", '/r:netstandard.dll',
        "/r:$ide\PublicAssemblies\System.Collections.Immutable.dll",
        "/r:$roslyn\Microsoft.CodeAnalysis.dll", "/r:$roslyn\Microsoft.CodeAnalysis.Workspaces.dll") $vs
}
finally {
    $env:TEMP, $env:TMP = $oldTemp, $oldTmp
    Pop-Location
    if ($created -and (Test-Path -LiteralPath $work)) {
        $dir = Get-Item -LiteralPath $work
        if ($dir.Parent.FullName -ne $artifacts.FullName -or $dir.Name -notmatch '^regression-[0-9a-f]{32}$' -or
            ($dir.Parent.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unexpected test path $work." }
        Remove-Item -LiteralPath $dir.FullName -Recurse -Force
    }
}
