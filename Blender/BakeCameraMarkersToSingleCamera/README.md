# Bake Camera Markers to Single Camera

Blender の Timeline Marker に Bind Camera されたカメラ切り替えを、1つの新規カメラアニメーションへベイクするアドオンです。

## 対応バージョン

- Blender `5.1.1`
- Add-on `1.1.0`

## インストール

`BakeCameraMarkersToSingleCamera.zip` を Blender にドラッグ&ドロップするか、`Edit > Preferences > Add-ons > Install...` からzipファイルを指定してインストールします。

旧版の `Multi Camera Combine` を入れている場合は、Blender の Add-ons 画面で一度無効化または削除してから、この新版をインストールしてください。

## 使い方

1. Blender で複数カメラを作成します。
2. Timeline Marker を追加し、`Bind Camera to Markers` で各マーカーにカメラを割り当てます。
3. `scene.frame_start` と `scene.frame_end` をベイクしたい範囲に設定します。
4. `View3D > Sidebar > Tool > Bake Camera Markers` を開きます。
5. `Bake Camera Markers` を実行します。

## 動作

- `scene.frame_start` から `scene.frame_end` まで、各フレームで Blender が実際に解決した `scene.camera` を評価します。
- 評価されたカメラのトランスフォーム、レンズ、センサー、シフト、クリッピング、表示サイズ、DOF設定を新規カメラへキーフレームとしてベイクします。
- `Set Scene Camera` が有効な場合、作成したベイク済みカメラを `scene.camera` に設定します。
- `Run Viewport Render` が有効な場合のみ、ベイク後に Rendered 表示の Viewport Render Animation を実行します。
- Viewport Render 実行時は、元のカメラマーカーを一時的にベイク済みカメラへ差し替え、完了後に復元します。

## 注意

- `scene.frame_start` から `scene.frame_end` の範囲で有効なカメラマーカー設定が必要です。
- このアドオンの主目的はカメラマーカー挙動の単体カメラ化です。Cycles等の最終品質レンダーが目的の場合は、Blender標準のカメラマーカーのまま Render Animation する方が適しています。
