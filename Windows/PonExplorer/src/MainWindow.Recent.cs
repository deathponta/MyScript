using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PonExplorer;

// 左の欄の「最近アクセスしたフォルダ」
public partial class MainWindow
{
    // 押した行が先頭へ動くと、続けて押した時に別のフォルダが開く。ポインターが離れるまで並べ替えない
    void RecentChanged()
    {
        if (!RecentList.IsMouseOver) ShowRecent();
    }

    void RecentList_MouseLeave(object sender, MouseEventArgs e) => ShowRecent();

    void ShowRecent()
    {
        if (RecentList.Items.Cast<Place>().Select(p => p.FullPath).SequenceEqual(RecentFolders.Items)) return;
        var focused = RecentList.IsKeyboardFocusWithin;
        RecentList.ItemsSource = RecentFolders.Items.Select(path => new Place(PlaceName(path), path, BookmarkIcon(path))).ToList();
        ShowPlaces();
        if (!focused) return;
        RecentList.UpdateLayout();
        if (RecentList.ItemContainerGenerator.ContainerFromIndex(Math.Max(0, RecentList.SelectedIndex)) is ListBoxItem row) row.Focus();
    }

    // null なら全部
    void RemoveRecent(string? folder)
    {
        if (folder is null) RecentFolders.Clear();
        else RecentFolders.Remove(folder);
        ShowRecent();
    }

    // 低い窓でも、ブックマークの行が残るようにする
    void Sidebar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var rows = e.NewSize.Height - 125; // 見出し 3 つと余白を除いた高さ
        RecentList.MaxHeight = Math.Clamp(rows * 0.3, 24, 250);
        DriveList.MaxHeight = Math.Clamp(rows * 0.4, 24, 180);
    }
}
