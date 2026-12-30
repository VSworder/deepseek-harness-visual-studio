# Offline Windows fixture for run_tests. Use a new or empty directory on a development drive.
# Example: .\tests\test-fixture.ps1 -Destination .\artifacts\sample -Slow
param(
    [Parameter(Mandatory = $true)][string]$Destination,
    [switch]$Passing,
    [switch]$Slow,
    [string]$OfflineSource = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft SDKs\NuGetPackages')
)
$ErrorActionPreference = 'Stop'
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'
$OfflineSource = (Get-Item -LiteralPath $OfflineSource).FullName
$sdk = Get-ChildItem -LiteralPath (Join-Path $env:ProgramFiles 'dotnet\sdk') -Directory |
    Where-Object { $_.Name -match '^9\.0\.\d+$' } |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdk) { throw 'This offline fixture requires the .NET 9 SDK.' }
if (Test-Path -LiteralPath $Destination) {
    if (-not (Test-Path -LiteralPath $Destination -PathType Container) -or
        (Get-ChildItem -LiteralPath $Destination -Force | Select-Object -First 1)) {
        throw 'Destination must be a new or empty directory.'
    }
} else {
    New-Item -ItemType Directory -Path $Destination | Out-Null
}
$root = (Get-Item -LiteralPath $Destination).FullName
function Write-FixtureFile([string]$Name, [string]$Contents) {
    [IO.File]::WriteAllText((Join-Path $root $Name), $Contents, [Text.UTF8Encoding]::new($false))
}
Write-FixtureFile 'global.json' ('{"sdk":{"version":"' + $sdk.Name + '","rollForward":"disable"}}')
Write-FixtureFile 'NuGet.config' ('<configuration><packageSources><clear/><add key="offline" value="' +
    [Security.SecurityElement]::Escape($OfflineSource) + '"/></packageSources></configuration>')
Write-FixtureFile 'Directory.Build.props' @'
<Project>
  <PropertyGroup>
    <TargetFramework>net9.0</TargetFramework>
    <IsTestProject>true</IsTestProject>
    <NuGetAudit>false</NuGetAudit>
    <RestorePackagesPath>$(MSBuildThisFileDirectory).packages</RestorePackagesPath>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.10.0-preview-24080-01" />
    <PackageReference Include="MSTest.TestAdapter" Version="3.1.1" />
    <PackageReference Include="MSTest.TestFramework" Version="3.1.1" />
  </ItemGroup>
</Project>
'@
Write-FixtureFile 'Example.sln' @'
Microsoft Visual Studio Solution File, Format Version 12.00
# Visual Studio Version 17
Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "First", "First\First.csproj", "{89A101D0-9638-444A-B5C4-5CBE1A18E6E4}"
EndProject
Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Second", "Second\Second.csproj", "{D95B4112-F2B9-4C7C-8007-7365BC09238B}"
EndProject
Global
    GlobalSection(SolutionConfigurationPlatforms) = preSolution
        Debug|Any CPU = Debug|Any CPU
        Release|Any CPU = Release|Any CPU
    EndGlobalSection
    GlobalSection(ProjectConfigurationPlatforms) = postSolution
        {89A101D0-9638-444A-B5C4-5CBE1A18E6E4}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
        {89A101D0-9638-444A-B5C4-5CBE1A18E6E4}.Debug|Any CPU.Build.0 = Debug|Any CPU
        {89A101D0-9638-444A-B5C4-5CBE1A18E6E4}.Release|Any CPU.ActiveCfg = Release|Any CPU
        {89A101D0-9638-444A-B5C4-5CBE1A18E6E4}.Release|Any CPU.Build.0 = Release|Any CPU
        {D95B4112-F2B9-4C7C-8007-7365BC09238B}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
        {D95B4112-F2B9-4C7C-8007-7365BC09238B}.Debug|Any CPU.Build.0 = Debug|Any CPU
        {D95B4112-F2B9-4C7C-8007-7365BC09238B}.Release|Any CPU.ActiveCfg = Release|Any CPU
        {D95B4112-F2B9-4C7C-8007-7365BC09238B}.Release|Any CPU.Build.0 = Release|Any CPU
    EndGlobalSection
EndGlobal
'@
foreach ($project in 'First', 'Second') {
    New-Item -ItemType Directory -Path (Join-Path $root $project) | Out-Null
    Write-FixtureFile "$project\$project.csproj" '<Project Sdk="Microsoft.NET.Sdk" />'
}
Write-FixtureFile 'First\Cases.cs' @'
using Microsoft.VisualStudio.TestTools.UnitTesting;
[TestClass] public class FirstCases
{
    [TestMethod] public void Works() { Assert.AreEqual(4, 2 + 2); }
    [TestMethod, Ignore] public void Skipped() { }
}
'@
$expected = if ($Passing) { 4 } else { 5 }
$slowCase = if ($Slow) {
    @'
    [TestMethod] public void Slow()
    {
        var marker = System.IO.Path.Combine(System.AppContext.BaseDirectory, "slow.pid");
        System.IO.File.WriteAllText(marker, System.Environment.ProcessId.ToString());
        System.Threading.Thread.Sleep(90000);
    }
'@
}
Write-FixtureFile 'Second\Cases.cs' @"
using Microsoft.VisualStudio.TestTools.UnitTesting;
[TestClass] public class SecondCases
{
    [TestMethod] public void Addition() { Assert.AreEqual($expected, 2 + 2, "fixture assertion"); }
$slowCase
}
"@

$settings = @{
    DOTNET_CLI_HOME = "$root\.cli"; TEMP = "$root\.tmp"; TMP = "$root\.tmp"
    DOTNET_CLI_TELEMETRY_OPTOUT = '1'; DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'; DOTNET_NOLOGO = '1'
    DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'; NUGET_SCRATCH = "$root\.tmp\NuGet"
}
New-Item -ItemType Directory -Path $settings.TEMP | Out-Null
$saved = @{}
Push-Location -LiteralPath $root
try {
    foreach ($key in $settings.Keys) {
        $saved[$key] = [Environment]::GetEnvironmentVariable($key)
        [Environment]::SetEnvironmentVariable($key, $settings[$key])
    }
    & $dotnet restore Example.sln --configfile NuGet.config -nr:false -m:1
    if ($LASTEXITCODE -ne 0) { throw "Offline restore failed with exit code $LASTEXITCODE." }
    Write-Host "Ready: $root\Example.sln"
} finally {
    foreach ($key in $saved.Keys) { [Environment]::SetEnvironmentVariable($key, $saved[$key]) }
    Pop-Location
}
