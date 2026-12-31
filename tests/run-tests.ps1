# Offline regression suite. No running IDE, solution or installed DSH required.
# .\tests\run-tests.ps1 [-VsInstallRoot <Visual Studio directory>] [-Minute] [-MixedGate]
# Only -MixedGate needs an installed DSH runtime and the v0.2.2 and v0.3.0 Git tags.
# DSH_TEST_ROOT may point to an installed @deepseek-ai/dsh package. On
# customized installations DSH_TEST_STOCK_ROOT may point to a directory with
# matching stock dsh-tools/ and dsh-user-approval/ packages for the probe only.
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
    Invoke-TestProgram $node @('--check', 'tests\semantic-vs.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\project-vs.test.mjs')
    foreach ($module in 'paging','origin','compile','related','nuget') {
        Invoke-TestProgram $node @('--check', "tests\$module-vs.test.mjs")
    }
    Invoke-TestProgram $node @('--check', 'tests\patch-review.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\intent-review.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\dsh-mixed.test.mjs')
    Invoke-TestProgram $node @('--check', 'tests\cpp-vs.test.mjs')
    Write-Host 'Node integration scripts passed syntax checks.'

    $setup = 'src\DeepSeekHarness.Setup'
    $source = 'src\DeepSeekHarness.VS'
    $bridge = 'src\DeepSeekHarness.Bridge'
    $files = @(Get-ChildItem -Path "$bridge\*.cs" | ForEach-Object { $_.FullName })
    Invoke-CSharpTest ReviewSnapshotsTests ($files + "$source\ReviewSnapshots.cs")
    Invoke-CSharpTest SuggestionWorkerTests "$source\SuggestionWorker.cs"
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
            $runtime = Get-Content -LiteralPath "$env:DSH_TEST_ROOT\package.json" -Encoding UTF8 -Raw | ConvertFrom-Json
            Write-Host "Running mixed gate checks with DSH $($runtime.version)"
            if ($env:DSH_TEST_STOCK_ROOT) {
                Write-Host 'Using stock dsh-tools and dsh-user-approval in isolated DSH test processes.'
            }
            $harness = Join-Path $work 'BridgeHarness.exe'
            Invoke-TestProgram $compiler (@('/nologo', '/langversion:latest', '/codepage:65001',
                '/r:System.Web.Extensions.dll', "/out:$harness", 'tests\BridgeHarness.cs') + $files)
            foreach ($case in 'current', 'standard', 'upgrade-030', 'legacy-030', 'legacy', 'legacy-first', 'legacy-last', 'two-current', 'aliased-current') {
                Invoke-TestProgram $node @('tests\dsh-mixed.test.mjs', $harness, $case)
            }
            $patch = & $node -e @'
const host = require('node:module').createRequire(require('node:path').join(process.env.DSH_TEST_ROOT, 'package.json'));
try { host.resolve('@deepseek-ai/dsh-fs-patch'); console.log('available'); }
catch (error) { if (error.code !== 'MODULE_NOT_FOUND') throw error; }
'@
            if ($LASTEXITCODE -ne 0) { throw 'Could not check DSH patch support.' }
            if ($patch -eq 'available') { Invoke-TestProgram $node @('tests\patch-review.test.mjs') }
            else { Write-Host 'No dsh-fs-patch in this runtime. Skipping the patch parser integration test.' }
            Invoke-TestProgram $node @('tests\intent-review.test.mjs')
        }
        finally { $env:DSH_TEST_ROOT = $oldDshRoot }
    }
    Invoke-CSharpTest LauncherTests @("$setup\BridgeInstaller.cs", "$setup\DshLocator.cs")
    Invoke-CSharpTest IdeReportsTests "$source\IdeReports.cs"
    Invoke-CSharpTest ProjectImpactTests "$source\ProjectImpact.cs"
    Invoke-CSharpTest SourceLinesTests @("$source\SourceLines.cs", "$source\LocalProjectFile.cs", "$bridge\JsonRpc.cs")
    Invoke-CSharpTest NuGetReportTests "$source\NuGetReport.cs" $vs
    Invoke-CSharpTest SourceOriginTests "$source\SourceOrigin.cs"
    Invoke-CSharpTest CppIncludeTests "$source\CppIncludes.cs"
    Invoke-CSharpTest DiagnosticSnapshotsTests @("$source\IdeReports.cs", "$source\DiagnosticSnapshots.cs")
    Invoke-CSharpTest EditorReportsTests "$source\EditorReports.cs"
    $testWindow = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\TestWindow\Microsoft.VisualStudio.TestWindow.Interfaces.dll'
    Invoke-CSharpTest ExplorerReportsTests @("$source\ExplorerReports.cs", "/r:$testWindow") $testWindow
    Invoke-CSharpTest SearchReportsTests "$source\SearchReports.cs"
    Invoke-CSharpTest OutputReportsTests "$source\OutputReports.cs"
    Invoke-CSharpTest BuildReportsTests @("$source\ProjectBuild.cs", "$source\BuildReports.cs", "$source\IdeReports.cs")
    Invoke-CSharpTest ProjectBuildTests @("$source\ProjectBuild.cs", "$source\BuildReports.cs", "$source\IdeReports.cs")
    Invoke-CSharpTest TestReportsTests @("$source\TestSelection.cs", "$source\TestRunner.cs", "$source\TestProcess.cs",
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
    $managed = @('/r:netstandard.dll', "/r:$roslyn\Microsoft.CodeAnalysis.CSharp.dll",
        "/r:$roslyn\Microsoft.CodeAnalysis.VisualBasic.dll", "/r:$ide\PublicAssemblies\System.Collections.Immutable.dll",
        "/r:$roslyn\Microsoft.CodeAnalysis.dll", "/r:$roslyn\Microsoft.CodeAnalysis.Workspaces.dll")
    Invoke-CSharpTest RelatedTests (@("$source\RelatedTestQuery.cs") + $managed) $vs
    Invoke-CSharpTest CompilePreviewTests (@("$source\CompilePreview.cs", "$source\ChangePreview.cs") + $managed) $vs
    Invoke-CSharpTest DocumentOutlineTests @("$source\DocumentOutline.cs", '/r:netstandard.dll',
        "/r:$ide\PublicAssemblies\System.Collections.Immutable.dll",
        "/r:$roslyn\Microsoft.CodeAnalysis.dll", "/r:$roslyn\Microsoft.CodeAnalysis.Workspaces.dll") $vs
    Invoke-CSharpTest SemanticQueriesTests @("$source\SemanticQueries.cs", "$source\SearchReports.cs", '/r:netstandard.dll',
        "/r:$roslyn\Microsoft.CodeAnalysis.CSharp.dll", "/r:$roslyn\Microsoft.CodeAnalysis.VisualBasic.dll",
        "/r:$ide\PublicAssemblies\System.Collections.Immutable.dll",
        "/r:$roslyn\Microsoft.CodeAnalysis.dll", "/r:$roslyn\Microsoft.CodeAnalysis.Workspaces.dll") $vs
    Invoke-CSharpTest RenamePreviewTests @("$source\RenamePreview.cs", '/r:netstandard.dll',
        "/r:$roslyn\Microsoft.CodeAnalysis.CSharp.dll", "/r:$roslyn\Microsoft.CodeAnalysis.VisualBasic.dll",
        "/r:$ide\PublicAssemblies\System.Collections.Immutable.dll",
        "/r:$roslyn\Microsoft.CodeAnalysis.dll", "/r:$roslyn\Microsoft.CodeAnalysis.Workspaces.dll") $vs
    Invoke-CSharpTest ChangePreviewTests @("$source\ChangePreview.cs", "$source\ActionPreviews.cs", "$source\SuggestionWorker.cs", '/r:netstandard.dll',
        "/r:$roslyn\Microsoft.CodeAnalysis.CSharp.dll", "/r:$roslyn\Microsoft.CodeAnalysis.VisualBasic.dll",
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
