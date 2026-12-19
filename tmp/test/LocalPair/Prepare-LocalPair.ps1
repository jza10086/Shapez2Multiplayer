# Windows / PowerShell 7. Build two private local test profiles.
# Run once from a fresh checkout. No game files or saves are redistributed.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$GameDirectory,
    [Parameter(Mandatory)][string]$ModDirectory,
    [string]$InputSave,
    [string]$WorkshopDirectory,
    [switch]$CheckOnly
)
$ErrorActionPreference = 'Stop'
$game = (Resolve-Path -LiteralPath $GameDirectory).Path
$modFolder = (Resolve-Path -LiteralPath $ModDirectory).Path
$work = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\smooth'))
$base = Join-Path $work 'profiles'
$local = Join-Path $env:USERPROFILE 'AppData\LocalLow\Shapez2Multiplayer Lab'
if (!$WorkshopDirectory) {
    $steam = Split-Path (Split-Path $game)
    $WorkshopDirectory = Join-Path $steam 'workshop\content\2162800'
}
$workshop = (Resolve-Path -LiteralPath $WorkshopDirectory).Path
$env:SPZ2_PATH = Join-Path $game 'shapez 2_Data\Managed'
$env:MONOMOD_PATH = Join-Path $workshop '3542712030'
$env:ModDir = $modFolder
$libs=[ordered]@{'3542712030'='MonoMod';'3720738866'='SystemTextJson';'3720742050'='HarmonyX';'3735218203'='Shapez2UILib';'3720740565'='SteamworksResolver';'mp'='Shapez2Multiplayer'}
foreach ($file in @("$game\shapez 2.exe","$env:SPZ2_PATH\Game.Core.dll","$env:MONOMOD_PATH\Mono.Cecil.dll","$modFolder\Shapez2Multiplayer.dll","$modFolder\manifest.json")) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing $file" }
}
foreach ($key in $libs.Keys) {
    if ($key -ne 'mp' -and !(Test-Path -LiteralPath "$workshop\$key\manifest.json")) { throw "Missing Workshop component $key" }
}
if ($InputSave) {
    $inputFile = Get-Item -LiteralPath $InputSave
    if ($inputFile.Extension -ne '.spz2' -or $inputFile.PSIsContainer) { throw 'InputSave must be a .spz2 file' }
    $uid = $inputFile.Directory.Name
    if ($uid -notmatch '^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$') { $uid = [Guid]::NewGuid().ToString() }
}
if ($CheckOnly) { Write-Output 'Found the game, mod and offline dependencies.'; return }
if ((Test-Path -LiteralPath $work) -or (Test-Path -LiteralPath $local)) {
    throw "Existing test root or profile link. Keep it intact. Use Start-LocalPair.ps1 for an existing pair."
}
if (Get-Process 'shapez 2' -ErrorAction SilentlyContinue) { throw 'Close shapez 2 before creating test copies.' }
[void](New-Item $base -ItemType Directory)
$env:DOTNET_CLI_HOME = Join-Path $work 'dotnet'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NUGET_PACKAGES = Join-Path $work 'nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $work 'http'
$env:TEMP = (New-Item "$work\temp" -ItemType Directory).FullName
$env:TMP = $env:TEMP
dotnet build "$PSScriptRoot\Shapez2LocalPair.csproj" -c Release -p:NuGetAudit=false
if ($LASTEXITCODE) { throw 'Local pair helper build failed' }
foreach ($role in @('Host','Client')) {
    $profile = Join-Path $base $role
    foreach ($sub in 'Local','Shared','mods','savegames') { [void](New-Item "$profile\$sub" -ItemType Directory) }
    [IO.File]::WriteAllText("$profile\Local\Display.json",'{"resolution.width":"1280","resolution.height":"720","window-mode":"Windowed","fps-limit":"FPS60","vsync":"Off"}')
    [IO.File]::WriteAllText("$profile\Local\Sound.json",'{"master-volume":"0","mute-in-background":"1"}')
    [IO.File]::WriteAllText("$profile\Shared\General.json",'{"language":"zh-Hans","telemetry":"0","preload-intro-shown":"1","last-changelog-entry":"1.3.0 Update","tutorial-completed":"1"}')
}
if ($InputSave) {
    Copy-Item -LiteralPath $inputFile.FullName -Destination "$work\input.spz2"
    [IO.File]::WriteAllText("$work\uid.txt",$uid)
    $slot = New-Item "$base\Host\savegames\$uid" -ItemType Directory
    Copy-Item -LiteralPath $inputFile.FullName -Destination $slot.FullName
}

# Change the storage location only in the four new copies. Unity's app.info
# alone does not isolate all preference access on this game build.
[void][Reflection.Assembly]::LoadFrom("$env:MONOMOD_PATH/Mono.Cecil.dll")
function Set-IsolatedPlayerDataRoot([string]$managed,[string]$profile){
  $routes=@{'Game.Core.dll'='^GameEnvironment$'; 'Unity.Core.dll'='^(GlobalGamePreferences|JsonGamePreferences)$'; 'Game.Hud.View.Model.dll'='^AchievementInitializationStep$'; 'Game.Orchestration.dll'='^AchievementInitializationBlindStep$'}
  foreach($dll in $routes.Keys){
    $original=Join-Path $env:SPZ2_PATH $dll
    $dst=Join-Path $managed $dll
    if((Get-Item $managed).Attributes -band [IO.FileAttributes]::ReparsePoint){throw 'Expected a private Managed directory'}
    if(Test-Path -LiteralPath $dst){throw "Refusing to overwrite an existing assembly: $dst"}
    $resolver=New-Object Mono.Cecil.DefaultAssemblyResolver
    $resolver.AddSearchDirectory($env:SPZ2_PATH)
    $reader=New-Object Mono.Cecil.ReaderParameters
    $reader.AssemblyResolver=$resolver
    $module=[Mono.Cecil.ModuleDefinition]::ReadModule($original,$reader)
    try{
      $count=0
      foreach($t in $module.Types){
        if($t.Name -notmatch $routes[$dll]){continue}
        foreach($type in (@($t) + @($t.NestedTypes))){
          foreach($method in $type.Methods){
            if(!$method.HasBody){continue}
            foreach($ins in $method.Body.Instructions){
              if($ins.OpCode.Name -eq 'call' -and $ins.Operand.FullName -eq 'System.String UnityEngine.Application::get_persistentDataPath()'){
                $ins.OpCode=[Mono.Cecil.Cil.OpCodes]::Ldstr
                $ins.Operand=$profile
                $count++
              }
            }
          }
        }
      }
      if($count -ne $(if($dll -eq 'Unity.Core.dll'){2}else{1})){throw "Unsupported version of $dll ($count)"}
      $module.Write($dst)
      "Redirected $dll ($count)"
    }finally{$module.Dispose();$resolver.Dispose()}
  }
}
foreach($role in @('Host','Client')){
  $dir="$work/twins/$role"
  $data="$dir/shapez 2_Data"
  $managed="$data/Managed"
  $profile=(Resolve-Path "$work/profiles/$role").Path
  New-Item $managed -Force -ItemType Directory | Out-Null
  Copy-Item -LiteralPath "$game/shapez 2.exe","$game/UnityPlayer.dll","$game/UnityCrashHandler64.exe" -Destination $dir
  foreach($item in 'MonoBleedingEdge','D3D12'){
    if(!(Test-Path "$dir/$item")){New-Item -ItemType SymbolicLink -Path "$dir/$item" -Target "$game/$item" | Out-Null}
  }
  foreach($f in Get-ChildItem -LiteralPath "$game/shapez 2_Data") {
    if($f.Name -in 'Managed','boot.config','app.info'){continue}
    $name=$f.Name
    if(!(Test-Path "$data/$name")){New-Item -ItemType SymbolicLink -Path "$data/$name" -Target $f.FullName | Out-Null}
  }
  Get-Content -LiteralPath "$game/shapez 2_Data/boot.config" | Where-Object {$_ -notmatch '^single-instance='} | Set-Content -Encoding ascii -LiteralPath "$data/boot.config"
  [IO.File]::WriteAllText("$data/app.info","Shapez2Multiplayer Lab"+[char]10+$role+[char]10)
  Set-IsolatedPlayerDataRoot $managed $profile
  foreach($f in Get-ChildItem -LiteralPath $env:SPZ2_PATH -File){
    if(!(Test-Path -LiteralPath (Join-Path $managed $f.Name))){Copy-Item -LiteralPath $f.FullName -Destination $managed}
  }
}
foreach($role in @('Host','Client')){
 foreach($k in $libs.Keys){
   $source=if($k -eq 'mp'){$modFolder}else{"$workshop/$k"}
   $target="$work/profiles/$role/mods/$($libs[$k])"
   New-Item $target -ItemType Directory -Force | Out-Null
   Get-ChildItem -LiteralPath $source -File | Where-Object { $_.Extension -in @('.dll','.json','.png','.txt') -or $_.Name -eq 'LICENSE' } | ForEach-Object {Copy-Item -LiteralPath $_.FullName -Destination $target}
   $manifest=Get-Content -LiteralPath "$target/manifest.json" -Raw -Encoding UTF8 | ConvertFrom-Json
   foreach($dep in $manifest.Dependencies){
    $id=$dep.ModId -replace '^steam:',''
    if($libs.Contains($id)){$dep.ModId='local:'+$libs[$id]}else{throw "Unknown dependency $($dep.ModId)"}
   }
   [IO.File]::WriteAllText("$target/manifest.json",($manifest|ConvertTo-Json -Depth 10))
 }
}
foreach ($role in @('Host','Client')) {
    $dest = New-Item "$base/$role/mods/Shapez2LocalPair" -ItemType Directory
    Copy-Item -LiteralPath "$PSScriptRoot/bin/Release/netstandard2.1/Shapez2LocalPair.dll","$PSScriptRoot/manifest.json" -Destination $dest.FullName
}
[IO.File]::WriteAllText("$work/game-path.txt",$game)
[void](New-Item -ItemType Junction -Path $local -Target $base)
Write-Output "Pair created in $work"
Write-Output 'Run Start-LocalPair.cmd -Manual for the initial launch. Accept any game prompts in both windows.'
