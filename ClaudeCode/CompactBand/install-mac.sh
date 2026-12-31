#!/bin/bash
# settings.json の env.CLAUDE_CODE_PLUGIN_DIRS に、このフォルダを足す。--remove で外す。
set -u
fail() { printf '\n  できなかった。\n  %s\n\n' "$1"; exit 1; }

root="$(cd "$(dirname "$0")" && pwd)" || fail 'フォルダを開けない。'
[ -f "$root/hooks/register.tsx" ] || fail 'ファイルが足りない。zip を開いて出てきたフォルダの中の物を使ってね。'
case "$root" in *:*) fail 'フォルダの名前に : が入っている。: の無い場所へ動かしてね。' ;; esac
mode="${1:-}"
dir="${CLAUDE_CONFIG_DIR:-$HOME/.claude}"
file="$dir/settings.json"

read -r -d '' js <<'JS'
ObjC.import('Foundation')
function run(argv) {
  const [file, root, mode] = argv
  const name = 'CLAUDE_CODE_PLUGIN_DIRS'
  let text = ''
  if ($.NSFileManager.defaultManager.fileExistsAtPath(file)) {
    text = ObjC.unwrap($.NSString.stringWithContentsOfFileEncodingError(file, $.NSUTF8StringEncoding, null))
    if (typeof text !== 'string') throw new Error('unreadable')
  }
  const settings = text.trim() ? JSON.parse(text) : {}
  const env = settings.env || {}
  // 別の場所に置いた CompactBand は外す。二つ読むとボタンの帯が二本出る。
  const dirs = String(env[name] || '').split(':').filter(d => {
    const path = d.trim().replace(/\/+$/, '')
    return path && path !== root && path.split('/').pop().replace(/[-_ ]/g, '').toLowerCase() !== 'compactband'
  })
  if (mode !== '--remove') dirs.push(root)
  if (dirs.length) settings.env = Object.assign(env, { [name]: dirs.join(':') })
  else delete env[name]
  return JSON.stringify(settings, null, 2)
}
JS

out="$(osascript -l JavaScript -e "$js" "$file" "$root" "$mode" 2>/dev/null)" && [ -n "$out" ] ||
  fail "設定ファイルを読めないので、何も変えずに止めた: $file"
mkdir -p "$dir" || fail "フォルダを作れない: $dir"
if [ -f "$file" ]; then cp -p "$file" "$file.compact-band.bak" || fail '控えを作れないので、何も変えずに止めた。'; fi
printf '%s\n' "$out" > "$file" || fail "書き込めない: $file"

if [ "$mode" = '--remove' ]; then printf '\n  はずせたよ！\n'; else printf '\n  できたよ！\n  このフォルダは消したり動かしたりしないでね。\n'; fi
printf '  Mac を再起動してから、Claude を開いてね。\n\n'
