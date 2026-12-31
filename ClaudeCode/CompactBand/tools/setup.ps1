# settings.json の env.CLAUDE_CODE_PLUGIN_DIRS に、このフォルダを足す / 外す。
# 他の設定の並びや書式を崩さないよう、該当箇所だけを書き換える。
param([switch]$Remove)
$ErrorActionPreference = 'Stop'
# 端末の文字コードが日本語でなくても、メッセージを化けさせない
try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false } catch { }
$Name = 'CLAUDE_CODE_PLUGIN_DIRS'

function Skip-String([string]$t, [int]$i) {
  for ($i++; $t[$i] -ne '"'; $i++) { if ($t[$i] -eq '\') { $i++ } }
  $i + 1
}

# $open の { の直下にある key と値の位置を返す
function Get-Members([string]$t, [int]$open) {
  $i = $open + 1
  while ($true) {
    while ("$($t[$i])" -match '[\s,]') { $i++ }
    if ($t[$i] -ne '"') { return }
    $keyStart = $i
    $i = Skip-String $t $i
    $key = $t.Substring($keyStart + 1, $i - $keyStart - 2)
    while ("$($t[$i])" -match '[\s:]') { $i++ }
    $start = $i
    $depth = 0
    while ($true) {
      $c = $t[$i]
      if ($c -eq '"') { $i = Skip-String $t $i; if ($depth -eq 0) { break }; continue }
      if ('{['.Contains("$c")) { $depth++ }
      elseif ('}]'.Contains("$c")) {
        if ($depth -eq 0) { break }
        $depth--
        if ($depth -eq 0) { $i++; break }
      }
      elseif ($depth -eq 0 -and "$c" -match '[\s,]') { break }
      $i++
    }
    [pscustomobject]@{ Key = $key; KeyStart = $keyStart; Start = $start; End = $i }
  }
}

function Add-Member-Text([string]$t, [int]$open, [string]$member, [string]$indent) {
  $rest = $t.Substring($open + 1)
  $comma = if ($rest.TrimStart().StartsWith('}')) { "`n" + $indent.Substring(2) } else { ',' }
  if ($comma -ne ',') { $rest = $rest.TrimStart() }
  $t.Substring(0, $open + 1) + "`n" + $indent + $member + $comma + $rest
}

try {
  $root = (Split-Path -Parent $PSScriptRoot)
  if (-not (Test-Path -LiteralPath (Join-Path $root 'hooks\register.tsx'))) {
    throw 'ファイルが足りない。zip を「すべて展開」してから、もう一度ダブルクリックしてね。'
  }
  if ($root.Contains(';')) { throw 'フォルダの名前に ; が入っている。; の無い場所へ動かしてね。' }

  $dir = if ($env:CLAUDE_CONFIG_DIR) { $env:CLAUDE_CONFIG_DIR } else { Join-Path $env:USERPROFILE '.claude' }
  $file = Join-Path $dir 'settings.json'
  $exists = Test-Path -LiteralPath $file
  $before = if ($exists) { [IO.File]::ReadAllText($file) } else { '' }
  $text = if ($before.Trim()) { $before } else { "{}`n" }
  try { $null = $text | ConvertFrom-Json } catch { throw "設定ファイルの書き方が壊れているので、何も変えずに止めた: $file" }

  $open = $text.IndexOf('{')
  $envMember = @(Get-Members $text $open) | Where-Object { $_.Key -ceq 'env' } | Select-Object -First 1
  $members = @()
  if ($envMember) {
    if ($text[$envMember.Start] -ne '{') { throw "設定の env が { } の形ではないので、何も変えずに止めた: $file" }
    $members = @(Get-Members $text $envMember.Start)
  }
  $index = -1
  for ($n = 0; $n -lt $members.Count; $n++) { if ($members[$n].Key -ceq $Name) { $index = $n } }

  $dirs = @()
  if ($index -ge 0) {
    $m = $members[$index]
    $value = ('{"v":' + $text.Substring($m.Start, $m.End - $m.Start) + '}' | ConvertFrom-Json).v
    # 別の場所に置いた CompactBand は外す。二つ読むとボタンの帯が二本出る。
    $dirs = @("$value".Split(';') | Where-Object {
      $_.Trim() -and (($_.Trim().TrimEnd('\', '/') -split '[\\/]')[-1] -replace '[-_ ]', '') -ne 'compactband' -and
      $_.Trim().TrimEnd('\', '/').Replace('\', '/') -ne $root.Replace('\', '/')
    })
  }
  if (-not $Remove) { $dirs += $root.Replace('\', '/') }
  $json = '"' + ($dirs -join ';').Replace('\', '\\') + '"'

  if ($index -ge 0 -and $dirs.Count) {
    $text = $text.Substring(0, $m.Start) + $json + $text.Substring($m.End)
  } elseif ($index -ge 0) {
    if ($index + 1 -lt $members.Count) { $from = $m.KeyStart; $to = $members[$index + 1].KeyStart }
    elseif ($index -gt 0) { $from = $members[$index - 1].End; $to = $m.End }
    else { $from = $m.KeyStart; $to = $m.End }
    $text = $text.Remove($from, $to - $from)
  } elseif ($dirs.Count) {
    $member = '"' + $Name + '": ' + $json
    if ($envMember) { $text = Add-Member-Text $text $envMember.Start $member '    ' }
    else { $text = Add-Member-Text $text $open ("`"env`": {`n    $member`n  }") '  ' }
  }

  $after = ($text | ConvertFrom-Json).env.$Name
  if ("$after" -ne ($dirs -join ';')) { throw '書き換えの結果が合わないので、何も変えずに止めた。' }

  if ($text -cne $before -and ($exists -or $dirs.Count)) {
    $null = New-Item -ItemType Directory -Force -Path $dir
    if ($exists) { Copy-Item -LiteralPath $file -Destination "$file.compact-band.bak" -Force }
    [IO.File]::WriteAllText($file, $text, (New-Object Text.UTF8Encoding $false))
  }

  Write-Host ''
  if ($Remove) { Write-Host '  はずせたよ！' -ForegroundColor Green }
  else { Write-Host '  できたよ！' -ForegroundColor Green }
  Write-Host '  パソコンを再起動してから、Claude を開いてね。'
  if (-not $Remove) { Write-Host '  このフォルダは消したり動かしたりしないでね。' }
  Write-Host ''
} catch {
  Write-Host ''
  Write-Host '  できなかった。' -ForegroundColor Red
  Write-Host "  $($_.Exception.Message)"
  Write-Host ''
  exit 1
}
