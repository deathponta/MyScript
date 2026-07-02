# MultiCameraCombine

Blender の Timeline Marker に Bind Camera された複数カメラのカットを、
Playblast 用の単体カメラへベイクし、Viewport Render Animation まで実行するアドオンです。

## 対応バージョン

- Blender `5.1.1`
- Add-on `1.0.0`

## インストール

`MultiCameraCombine.zip` を Blender にドラッグ&ドロップするか、
`Edit > Preferences > Add-ons > Install...` からzipファイルを指定してインストールします。

## 使い方

1. Blender で複数カメラを作成します。
2. Timeline Marker を追加し、`Bind Camera to Markers` で各マーカーにカメラを割り当てます。
3. `scene.frame_start` と `scene.frame_end` を Playblast したい範囲に設定します。
4. `View3D > Sidebar > Tool > Multi Camera Combine` を開きます。
5. `Combine Cameras and Playblast` を実行します。

## 動作

- `scene.frame_start` から `scene.frame_end` まで、各フレームで有効なカメラマーカーを評価します。
- 有効カメラのトランスフォーム、レンズ、センサー、シフト、クリッピング、表示サイズ、DOF設定を新規カメラへキーフレームとしてベイクします。
- `Set Scene Camera` が有効な場合、作成した単体カメラを `scene.camera` に設定します。
- `Run Playblast` が有効な場合、`bpy.ops.render.opengl(animation=True, view_context=False)` で Viewport Render Animation を実行します。
- 出力先、解像度、フォーマット、フレーム範囲は既存の `scene.render` 設定を使用します。

## 注意

- `scene.frame_start` 以前に、Bind Camera 済みの Timeline Marker が必要です。
- このアドオンは出力設定を独自に持ちません。実行前に Blender のレンダー設定で出力先やフォーマットを設定してください。
