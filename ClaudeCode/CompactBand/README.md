プロンプトの上の行に context 使用率、Compact の引数プリセット、Compact ボタンを出す mod。

## かんたんな入れ方

- Windows: `install.bat` をダブルクリックして、PC を再起動する
- Mac: ターミナルで `bash install-mac.sh` を実行して、再起動する

外す時は `uninstall.bat`、Mac は `bash install-mac.sh --remove`。絵入りの手順は `インストール方法.html` にある。

## 手で設定する

フォルダを一つ置く。`~/.claude/settings.json` の env にそのパスを宣言する。インストールも version bump も `plugin update` も要らん。

```json
"env": {
  "CLAUDE_CODE_PLUGIN_DIRS": "<compact-band を置いたフォルダのパス>"
}
```

zip を配る側なら、解凍した `compact-band` フォルダのパスをそのまま書け。`claude --plugin-dir <folder>` で 1 セッションだけ載せる手もある。

パスは絶対パスか `~` 始まりで書く。Mac なら `~/claude-mods/compact-band` のようになる。既に `env` があるなら、その中に 1 行足せ。

mod を増やしたらパスを区切り文字で足す。Windows は `;`、Mac と Linux は `:` だ。載っているかは `claude plugin list` の `compact-band@inline` と `Status: ✔ loaded` で分かる。

直したら `/reload-plugins`、またはセッションを開き直す。読み直す先はこのフォルダ自身だ。cache のコピーも version も挟まん。

## 行の中身

帯は 2 行だ。1 行目が hint、2 行目に `context <percent>%`、`preset` の四ボタン(`[none]` `実装` `デバッグ` `レビュー`)、そしてその右端へ `Compact` を行の残り一杯に坐らせる。

- `context <percent>%` の数字は、標準のコンテキスト画面と同じく圧縮用の窓に対する割合だ(`context.breakdown.percentage`)。`/autocompact 200k` にしていれば分母は 20 万になる。`SessionContextUsage` の `tokens` と `percent` は absent になり得る — fresh session、そして compact 直後だ(`absent until the first response of the live window`)。absent を 0 へ潰すと「新規セッションは 0%」という嘘が出る。測れてない時は `計測前` を dim で出し、% の字そのものを出さん。`$.session.usage()` が失敗した時も `計測前` を出し、ボタンは残す
- 数字は main の応答ごと、turn の終わり、圧縮の終わりに描き直す。帯は合図が無いと前の値を出し続けるので、`$.ui.invalidate('ui.render')` を呼んでいる
- 自動圧縮が走る量の 9 割に達すると数字が warning 色に変わる。自動圧縮が切ってある時は 85%
- `Compact` は 2 行目の右端で、行の残りを一杯に取る。`ButtonProps` には `width` も `flexGrow` も無いから、幅は Button 本体では取れん。`flexGrow={1}` の column Box(`key="grow"`)へ入れ、cross axis の stretch で幅を取らせる
- `Compact` の厚みは chip と揃える。card(`<Button>` の中に Box を入れる)は desktop が button を card の外側まで殖やすから、padding 分だけ太くなる。厚さを揃えるなら `label` だけの Button だ。card で幅を取った版がそれで、`Compact` だけ二段高く見えた
- 行を 3 行に殖やすのは悪なんよ。prompt が押し下げられ、ring の坐る位置が動く。`Compact` を独立の行に置いた版がそれで、操作行が二段になった
- JSX の child へ書いた `//` はコメントちゃう — 文字列だ、描かれる。`// card(...)は desktop が...` 四行を `<Box key="controls">` の child に置いた版がそれで、`Compact` の左へ説明文が塊で映った。JSX の中に書くなら `{/* ... */}` か、`return (` の上のような JS 側へ出せ。同じ手を preset の chip でも一度踏んどる。`claude plugin test` は通る — tree としては正当だからだ。だから test 側で握る: `no comment string is ever drawn`
- preset 四つは全部 `variant="secondary"`。chosen はラベルを `#c6613f` で塗る。`Text` の `color` は `Color` 型で、`ThemeKey` か raw の文字列(色名や hex)なら何でも通る。`ButtonProps` には `color` が無い(`key, label, hotkey, action, plain, dimColor, variant, role, autoFocus, hover, onPress` が全部だ)。塗れるのは Button の Text child だけで、`label` の代わりに `<Text color={...}>` を入れると chip の厚みは変わらん。残りは `dimColor` 抜けの明るさで示す。primary を二つ立てるのは悪だ — 「押せ」の目印が二つになって、Compact が選択肢の一本に見える。accent は Compact の一本に絞れ
- 既定は `[none]`。`[none]` のまま押すと引数無しで `/compact` が走る
- ボタンを押すと chosen に入り、その文章が `/compact` の後ろに付く。app で `/compact <指示>` と打つのと同じだ
- 押すのは `$.command.run({ command: 'compact', args })`。desktop の Code tab は headless ホストで、`$.session.compact()` はそこで reject する。slash 経路を使え
- turn 実行中でも `Compact` は押せる — 待ちが坐っとらん限り。`$.command.run` の doc は `the event command.run, queued and run once the session is idle` — engine が idle になるまで queue で待たせるだけだ。押せんようにするのは悪なんよ。`key="wait"` と `turn が終わったら押せる` は捨てた
- 押すと、作業中でも idle でも `Compact` は `Cued` に替わる(`$.state.queued`)。`Cued` の間は押しても何も起きん。圧縮が終わるか Stop で `Compact` に戻る。描き直しより速い連打だけは `compact は受付済み。終わるまで押せない` をトーストする
- `Button` に `disabled` は無い。desktop の標準キュー行へ mod が書き込む口も無い — `$.prompt.submit` の args は `command` を Omit する(`Omit<PromptSubmitInput, 'origin' | 'turnId' | 'wait' | 'context' | 'command' | 'isMeta'>`)から、plugin は slash command をあの queue へ入れられん。走らせる口は `$.command.run` 一本で、doc は `Runs a slash command as if the person typed /command args`, `its lines in the transcript` — 標準の表示へ乗るのは run が坐った時のその行だ
- 待ち印を立てるのは press。戻すのは圧縮の終わりだ。press の `finally` が戻し、press の await が engine に捨てられた時は `session.compact` の終わりが戻す。turn の終わりでは戻さん。圧縮はその後に走るからだ
- 中断の後始末は二つ。main の turn が Stop で終わったら(`turn.complete` の `isAborted`)印を戻す。圧縮の途中で終わりが拾えんかった印(`running`)は、次の main の `turn.start` で戻す。それでも `Cued` が残ったら、手で `/compact` を打てば戻る
- 待ちへ入るのは押した瞬間の chosen の args だ。待っている間に preset へ乗り換えても、queue に入っている run の文章は変わらん
- reload は `session.start` を走る。`$.state` は reload を跨ぐから、turn 中に reload すると待ちが残ってボタンが永久に待ちに坐る。だから `session.start` で `queued` と `running` を空にする
- 断られたら理由の文をそのままトーストする。握りつぶさん
- survey が帯を握っている時は行を空ける
- 2 行に抑えてある。`AbovePrompt` の `maxRows` は surface が決める(最大 5)。行が足りん時に hint と操作行のどちらが残るかは surface 側だ — ここからは確認できん。2 行目の contents が `bodyColumns` を超えて wrap する窓も実機で確かめろ

## hint の出し方

hint は 1 行だけ描く(`key="hint"`)。帯はつねに 2 行だ。

中身の決め打ちの順はこれだ: ring の乗った button が `preset-` で始まるならその項目、そうで無いなら chosen の項目。`$.state.focused` が ring、`$.state.preset` が chosen。

- 行を殖やしたらいかん。hint を操作行の下へ置くと prompt が押し下げられ、上へ殖やすと操作行ごと下がって ring の坐る位置が動く。1 行固定ならどちらも起きん
- hover で hint を出す手は捨てた。`ui.pointer` は backdrop の event で(`what the pointer did on the backdrop`)、Button の上を滑った事は mod へ一切届かん。残る口は宣言的な reveal だけだ: `display: "none"` の Box に `hover: { scope, display: 'flex' }` を付け、surface が pointer の group に対して hidden を flex にする。これは hook を走らせんし event も渡さん。だからこの手は必ず行を 1 行殖やす。ring の行と hover の行が同時に立って、操作行が 2 行分下がった。それが先日の「さらに上にフォーカスが表示される」の実体だ。1 行固定と hover reveal は両立せんと諦めろ
- `ui.focus` で ring の element key を `$.state.focused` へ持つ。`preset-` で始まらん element(`Compact`、engine の stop、element 無し)は空文字を書いて chosen の hint に戻す。terminal には pointer が無いから、この経路が hint の唯一の door だ
- ring が帯から prompt へ抜けた event が来る保証は無い。だから focused が `preset-` 以外を指す状態で止めろ。test の `a ring off the presets hands the hint row back to the pick` がそこを踏んである
- `Select` の dropdown はやめた。`SelectOption` は `{ value, label? }` の二字段で、popup は app が描く。開いている間に mod へ届くのは pick の `ui.select` 一本だけだ(`arrows move, Enter picks, Esc returns to the prompt`, `past any ui.key hook`)。マウスカーソルの乗った項目を mod が知る口は無い。だから四つを行に直に並べた
- hint は `PRESETS` の `title` と `hint` を繋いだ文。1 行に収まる短さに切れ。長い文は hint ではなく `args` に置け
- ring の移動は gate だ。hook が落ちると ring が止まる。だから `on('ui.focus', ...)` の registration に `.catch(($, e, next) => (next.called ? next(e) : {}))` を付けてある。`claude plugin validate` は `.catch` の無い gate hook を名前で挙げる(「gating hook without .catch」)。無視するな

## プリセット

`hooks/register.tsx` の `PRESETS` が種だ。value・name(ボタン)/title(hint 行の頭)/hint/args の五つを足せば四つ目のボタンとして増える。

| ボタン | 現れる hint | 渡す文章 |
| --- | --- | --- |
| `[none]` | 引数なしで /compact を走らせる | (無し) |
| 実装 | 実装・機能開発中: 差分・仕様・未完のTODOだけ残す | 変更したファイル一覧、確定した仕様・設計判断、未完のTODOのみを残し、過去の試行錯誤やコマンド出力ログは削除して |
| デバッグ | デバッグ・エラー調査中: 原因・失敗した試行・次の仮説だけ残す | 発生しているエラーの根本原因、試して失敗したアプローチ、次に検証すべき仮説のみを残し、長いスタックトレースや成功済みの確認ログは省略して |
| レビュー | リファクタリング・コードレビュー中: 規約・修正対象・未対応の指摘だけ残す | コーティング規約の制約、修正対象ファイル、残っている指摘事項のみを保持し、すでに修正完了した箇所の詳細は要約して |

選び結果と ring の位置は `$.state` の `preset` と `focused` に入る。待ちの入っている印は `queued`(boolean)で、press が立て、圧縮の終わりが戻し、`session.start` が空にする。`running`(boolean)は圧縮が走り始めた印だ。`types/index.d.ts` がその契約で、`claude plugin validate` は契約にない key への書き込みを通さん。hot reload でも両方残る。セッションを開き直すと `preset` は `[none]`、`focused` は空に戻る。

## 使いどころ

context の見積もりの見張り番だ。右下のチップを開かなくても、メッセージ欄の上の 2 行で window の何割を食ったか分かる。圧縮のたびにサマリへの指示を打ち直すのが面倒だから、場面ごとの指示を四つのボタンに置いておくのだ。Tab か click で ring を合わせれば、この後 /compact へ何が渡るかが行の上に読める。ring が居らん時は選んである項目の文が出っとる。

帯は `AbovePromptList` の行として積まれ、2 行を占める。他の mod の行とは干渉しない。

## 検証

このフォルダへ入って走らせろ。受け取った側もこの二つだけで通る。

```powershell
claude plugin test .
```

```powershell
claude plugin validate .
```

`tsconfig.check.json` はこの machine の一時型 folder を名で指した自分用の検査設定だ。配布物には入れん — 型のチェックは engine が型を書き出す場所が要るから、受け取った側には通らん。

35 tests。握ってあるのは次の通りだ: percent の無い `session.usage`(fresh session・compact 直後)で `%` の字が一つも出んと `計測前` が出る / preset は四つとも secondary で、明るい(chosen)のは 1 本だけ / 押すと明るさが次の項目へ移る / `variant="primary"` は `compact` の 1 本だけ / Box の `key="run"` は一本も立たん — card を捨てて厚みを chip と揃えた証拠だ / `key="grow"` の Box は `flexGrow` 1 / `key="controls"` の行の text が `context51%preset[none]実装デバッグレビューCompact` の並びそのもの — 二段になってない事と、行へ余計な文字列が混ざっとらん事の両方をこれで握る(`gap` は `FoundElement.text` の aggregate へ入らんから語句は繋がる)。`//` を含む Text も一本も立たん / Box の `key="wait"` は idle でも working でも一本も立たず、working でも `key="compact"` が立つ / turn 中でも idle でも、二回押して run は 1 本、トーストは `compact は受付済み。終わるまで押せない` が 1 個 / turn が普通に終わっても、subagent の turn が終わっても待ちは残る / 圧縮の終わり、手で打った `/compact` の終わり、main turn の Stop で待ちが戻る / 次の main turn は `running` の印だけを戻し、まだ始まっていない待ちは残す / `$.session.usage()` が失敗しても `Compact` は残る / 待ちの間は `isWorking` に関わらず `compact` の label が `Cued` で、押しても走らず、終われば `Compact` に戻る / keyed の行は idle でも working でも `hint` と `controls` の二つだけ / chosen のラベルの Text だけ `color` が `#c6613f` で、押すと塗りが次の項目へ移る / hint は `key="hint"` の 1 行しか立たん / その行は ring の項目を指す(ring が `preset-` 以外なら chosen に戻る)。`variant`、`flexGrow`、`color` は `FoundElement.props` へちゃんと現れる。`hover` は出ん(pointer は `Client` 専用)が、今は誰も使ってない。card の tree が kit を通るのは、engine の tree 検査が card を認めた証拠だ。`$` の call の stand-in は `{ value: ... }` を返さんといかん — `state.set` へ `{ isSet, version }` を直に返すと `returned neither { value } nor { deny }` で hook 自身が skip される。逆に event の base は event 自身の result を返す — `turn.complete` へ `{ value: { text } }` を返すと `returned no { text }` で skip され、`no implementation for turn.complete` になる。`$.turn.complete({ answer, durationMs, isAborted, turnId, reason })` で hook を走らせられる。`state.set` の stand-in を置くと書きが kit の store へ残らず、read は初期値へ戻る — 待ちの帳簿を見る test では state の stand-in を置くのは悪だ。

`claude plugin validate` は LICENSE と icon を文句言うが、それは plugin directory へ提出する時の checks だ。folder 直読みには無関係なので放ってある。
