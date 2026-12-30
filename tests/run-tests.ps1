# Offline regression suite. No running IDE, solution or installed DSH required.
# .\tests\run-tests.ps1 [-VsInstallRoot <Visual Studio directory>] [-Minute]
[CmdletBinding()]
param([string]$VsInstallRoot, [switch]$Minute)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $VsInstallRoot) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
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
    Write-Host 'Both Node integration scripts passed syntax checks.'

    $setup = 'src\DeepSeekHarness.Setup'
    $source = 'src\DeepSeekHarness.VS'
    $bridge = 'src\DeepSeekHarness.Bridge'
    Invoke-CSharpTest LauncherTests @("$setup\BridgeInstaller.cs", "$setup\DshLocator.cs")
    Invoke-CSharpTest IdeReportsTests "$source\IdeReports.cs"
    Invoke-CSharpTest SearchReportsTests "$source\SearchReports.cs"
    Invoke-CSharpTest OutputReportsTests "$source\OutputReports.cs"
    Invoke-CSharpTest BuildReportsTests @("$source\BuildReports.cs", "$source\IdeReports.cs")
    Invoke-CSharpTest TestReportsTests @("$source\TestRunner.cs", "$source\TestProcess.cs",
        "$source\TestReports.cs", "$source\JobQueue.cs", '/r:System.Xml.Linq.dll')
    $options = if ($Minute) { '--minute' }
    Invoke-CSharpTest JobQueueTests @("$source\JobQueue.cs", "$bridge\IIdeTool.cs",
        "$bridge\JsonRpc.cs", "$bridge\McpEndpoint.cs") $options

    $ide = Join-Path $vs 'Common7\IDE'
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
