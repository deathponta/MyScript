# AbSelectBaker 最小仕様

## 対応バージョン
- Blender `5.1.1`
- Script `1.1.6`

## 使い方
1. ベイク元Aを選択
2. ベイク先Bを最後に選択してアクティブにする
3. Text Editorで `AbSelectBaker.py` を `Run Script`
4. 自動表示ダイアログで実行

## 最低限の動作
- 2メッシュ選択時のみ実行（B=アクティブ）
- BにUVが無ければ自動作成（Smart UV Project）
- AとBで同じマテリアルを使っていれば、B側を自動分離
- ベイク中のみAをB位置へ移動し、終了後に元へ戻す
- Bを複製してケージを自動作成（`Keep Cage Object` がOFFなら削除）
- ベイク画像は重複時に `.001` 形式で連番作成
- ベイク後に画像を `pack()` し、Bの `Base Color` に接続

## 主なパラメータ
- `Image Name`: ベイク画像名のベース
- `Width / Height`: 解像度
- `Cage Offset`: ケージ膨張量
- `Margin`: ベイク余白
- `Keep Cage Object`: ケージ保持
- `Show Viewport Progress`: ビューポート左上に進捗表示

## 困ったとき
- `メッシュを2つ選択し、転送先をアクティブにしてください。`
  - A/Bの選択順とアクティブを再確認
- Run Scriptでダイアログが出ない
  - 3D Viewを開いた状態で再実行
- ベイク失敗
  - ステータスバーの `ベイク失敗（...）` のステップ名を確認

