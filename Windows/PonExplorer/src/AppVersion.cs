namespace PonExplorer;

// バージョンはここだけを直す。csproj の Version と同じ数字にすること
public static class AppVersion
{
    public const int Major = 1;
    public const int Minor = 0;
    public const int Patch = 2;

    public static string Text => $"v{Major}.{Minor}.{Patch}";

    // 更新履歴は新しい順。新リリースは先頭に足す
    public static readonly Release[] History =
    [
        new("v1.0.2", "2026-12-31",
        [
            "削除した項目をごみ箱から Undo で戻せるようにする",
        ]),
        new("v1.0.1", "2026-12-31",
        [
            "Delete キーでファイルをごみ箱へ削除できるようにする",
            "info ダイアログの高さを内容に合わせる",
        ]),
        new("v1.0.0", "2026-12-31",
        [
            "バージョン表示の info ボタンを追加",
            "同じフォルダを開く際に既存タブをアクティブにする",
            "PC 画面と容量ゲージ・複製・隠しファイル表示・保存先の選択を追加",
            "最近アクセスしたフォルダを追加し、更新日時を新しい順から並べる",
            "アドレスバーからフォルダをドラッグできるようにする",
            "矩形選択・名前の変更・元に戻すとファイルのドロップを追加",
            "標準の右クリックメニューと場所ごとの色設定などを追加",
            "検索窓とサムネイルの保存・自動更新を追加",
            "タブを外へドラッグして新しいウィンドウに分ける",
            "サムネイル表示と UI の色設定を追加",
            "Windows のファイラー PonExplorer を追加",
        ]),
    ];

    public static string HistoryText => string.Join("\n\n", History.Select(r =>
        $"{r.Version} ({r.Date})\n" + string.Join("\n", r.Items.Select(i => $"・{i}"))));

    public sealed record Release(string Version, string Date, string[] Items);
}
