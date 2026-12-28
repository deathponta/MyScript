using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace PonExplorer;

// 設定とキャッシュの保存先を選ぶ
public partial class MainWindow
{
    string? storageLost; // 保存先が見つからない間、他に案内が無ければ出しておく

    void CheckStorage()
    {
        var before = storageLost;
        storageLost = SettingsStore.IsMissing
            ? $"設定の保存先が見つからない: {SettingsStore.Folder}\nつないで起動し直すか、歯車の「フォルダを選ぶ」で選び直す。それまで設定は保存されない。" : null;
        if (storageLost != before && (MessageText.Text.Length == 0 || MessageText.Text == before)) ShowMessage(null);
    }

    void ShowStorage()
    {
        StorageText.Text = SettingsStore.Folder;
        ResetStorageButton.IsEnabled = !SamePath(SettingsStore.Folder, SettingsStore.Home);
    }

    void ChooseStorage_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        var dialog = new OpenFolderDialog { Title = "設定とキャッシュの保存先" };
        if (Directory.Exists(SettingsStore.Folder)) dialog.InitialDirectory = SettingsStore.Folder;
        if (dialog.ShowDialog(this) == true) AskAndMove(dialog.FolderName);
    }

    void ResetStorage_Click(object sender, RoutedEventArgs e)
    {
        SettingsPopup.IsOpen = false;
        AskAndMove(SettingsStore.Home);
    }

    void AskAndMove(string next)
    {
        SaveColor(); // パネルで変えた色を、移る前の設定に入れておく
        if (SamePath(Path.TrimEndingDirectorySeparator(next), SettingsStore.Folder)) return;
        var adopt = false;
        if (SettingsStore.HasSettings(next))
        {
            var answer = MessageBox.Show(this, $"このフォルダには、前に使っていた設定がある。\n{next}\n\nその設定を使うか?\n「いいえ」なら、今の設定に置き換える。", "PonExplorer",
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) return;
            adopt = answer == MessageBoxResult.Yes;
        }
        MoveStorage(next, adopt);
    }

    void MoveStorage(string next, bool adopt)
    {
        try
        {
            SettingsStore.MoveTo(next, adopt);
            TakeSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ShowMessage($"保存先を変えられない: {next}\n{e.Message}");
            return;
        }
        CollectCache();
        ShowMessage($"設定とキャッシュの保存先を変えた: {SettingsStore.Folder}");
    }

    // 途中で閉じても、残りは次の起動で移す
    static void CollectCache() => Task.Run(ThumbnailCache.Collect);
}
