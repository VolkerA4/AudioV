# Builds the widget (and its full-trust helper) and registers it for development.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$msbuild = 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe'
$deploy = 'C:\Program Files\Microsoft Visual Studio\18\Community\Common7\IDE\DeployAppRecipe.exe'

& $msbuild XboxGameBarProject.csproj -restore -p:Configuration=Debug -p:Platform=x64 -v:minimal -nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

# Creates the AppX layout and registers it (replacing any previous registration).
& $deploy 'bin\x64\Debug\XboxGameBarProject.build.appxrecipe'
if ($LASTEXITCODE -ne 0) { throw 'Deploy failed' }
