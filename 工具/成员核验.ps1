param([string]$KkDir = '')

[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

$projRoot = Split-Path -Parent $PSScriptRoot
$dll = Join-Path $projRoot '发布\KK_QuickScreencap.dll'
if (-not (Test-Path $dll)) {
  Write-Error "Compiled DLL not found: $dll (run 'python 编译.py' first)"
  exit 1
}

$K = $KkDir
if ([string]::IsNullOrWhiteSpace($K)) { $K = $env:KK_GAME_DIR }
if ([string]::IsNullOrWhiteSpace($K)) {
  $localCfg = Join-Path $projRoot '.local_paths.json'
  if (Test-Path $localCfg) {
    try {
      $json = Get-Content $localCfg -Raw -Encoding UTF8 | ConvertFrom-Json
      $K = $json.kk_dir
    } catch {}
  }
}

if ([string]::IsNullOrWhiteSpace($K) -or -not (Test-Path $K)) {
  Write-Error 'Koikatu / CharaStudio game directory not found. Pass -KkDir "<path>" or set $env:KK_GAME_DIR.'
  exit 1
}

$cecil = Join-Path $K 'BepInEx\core\Mono.Cecil.dll'
if (-not (Test-Path $cecil)) {
  Write-Error "Mono.Cecil.dll not found under: $cecil"
  exit 1
}
Add-Type -Path $cecil

$managedDir = Join-Path $K 'CharaStudio_Data\Managed'
if (-not (Test-Path $managedDir)) { $managedDir = Join-Path $K 'Koikatu_Data\Managed' }
if (-not (Test-Path $managedDir)) { $managedDir = Join-Path $K 'KoikatsuSunshine_Data\Managed' }

$providers = @(
  (Join-Path $K 'BepInEx\core\BepInEx.dll'),
  (Join-Path $managedDir 'UnityEngine.dll'),
  (Join-Path $managedDir 'mscorlib.dll'),
  (Join-Path $managedDir 'System.dll'),
  (Join-Path $managedDir 'System.Core.dll')
)
$prov = @{}
foreach ($f in $providers) {
  if (-not (Test-Path $f)) { continue }
  $as = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($f)
  $types = @{}
  foreach ($t in $as.MainModule.GetTypes()) {
    $types[$t.FullName] = $t
    if ($t.FullName -like '*`*') { $types[($t.FullName -replace '`\d+$','')] = $t }
  }
  $prov[$as.Name.Name] = $types
}

$a = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($dll)
$checked = 0; $loose = @(); $missing = @()
foreach ($mr in $a.MainModule.GetMemberReferences()) {
  $dt = $mr.DeclaringType
  if ($null -eq $dt -or $null -eq $dt.Scope) { continue }
  $scope = $dt.Scope.Name
  if (-not $prov.ContainsKey($scope)) { continue }
  $checked++
  $tn = $dt.FullName
  $tnBase = ($tn -replace '<.*$', '')
  $td = $null
  if ($prov[$scope].ContainsKey($tn)) { $td = $prov[$scope][$tn] }
  elseif ($prov[$scope].ContainsKey($tnBase)) { $td = $prov[$scope][$tnBase] }
  if ($null -eq $td) { $missing += ($scope + ' :: ' + $tn + ' (类型不存在)'); continue }
  $name = $mr.Name
  if ($mr -is [Mono.Cecil.MethodReference]) {
    $pc = $mr.Parameters.Count
    $exact = @($td.Methods | Where-Object { $_.Name -eq $name -and $_.Parameters.Count -eq $pc })
    if ($exact.Count -gt 0) { continue }
    $looseHit = @($td.Methods | Where-Object { $_.Name -eq $name })
    if ($looseHit.Count -gt 0) { $loose += ($scope + ' :: ' + $tn + '.' + $name + ' 需要 ' + $pc + ' 参，本体只有 ' + $looseHit[0].Parameters.Count) }
    else { $missing += ($scope + ' :: ' + $tn + '.' + $name + ' (' + $pc + ' 参)') }
  } else {
    $f1 = @($td.Fields | Where-Object { $_.Name -eq $name })
    $p1 = @($td.Properties | Where-Object { $_.Name -eq $name })
    if (($f1.Count + $p1.Count) -eq 0) { $missing += ($scope + ' :: ' + $tn + '.' + $name) }
  }
}
'检查跨程序集成员引用 ' + $checked + ' 个'
'精确命中 ' + ($checked - $missing.Count - $loose.Count) + ' ｜ 松散命中 ' + $loose.Count + ' ｜ 缺失 ' + $missing.Count
if ($loose.Count)   { '--- 松散命中 ---'; $loose   | ForEach-Object { '  ~ ' + $_ } }
if ($missing.Count) { '--- 缺失 ---';     $missing | ForEach-Object { '  X ' + $_ } }
if (($loose.Count + $missing.Count) -gt 0) { exit 1 }
