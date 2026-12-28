using System.Runtime.InteropServices;
using System.Windows;

namespace PonExplorer;

// 窓の位置と大きさ。倍率の違うモニターでもずれないよう、画面の画素で持つ
public sealed record WindowPlace(int X, int Y, int Width, int Height);

public partial class MainWindow
{
    // 最大化や最小化をしている時は、元に戻した時の位置
    WindowPlace? ReadPlace()
    {
        if (WindowState == WindowState.Normal) return GetWindowRect(Handle, out var now) ? now.ToPlace() : null;
        var placement = new Placement { Size = Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(Handle, ref placement)) return null;
        // この座標はタスクバーを除いた所から数えてある
        var normal = placement.Normal.ToPlace();
        var screen = ScreenOf(placement.Normal);
        return normal with { X = normal.X + screen.Work.Left - screen.Whole.Left, Y = normal.Y + screen.Work.Top - screen.Whole.Top };
    }

    void PutAt(WindowPlace place)
    {
        var (x, y, width, height) = Reachable(place);
        // 倍率の違うモニターへ移ると大きさが変えられるので、移った後でもう 1 回合わせる
        for (var i = 0; i < 2; i++) SetWindowPos(Handle, IntPtr.Zero, x, y, width, height, NoZOrder | NoActivate);
    }

    // モニターを外したり解像度を下げたりして、つかめない所へ出そうな時だけ、近いモニターの中へ寄せる
    static WindowPlace Reachable(WindowPlace place)
    {
        const int inset = 24, slack = 32; // 端に寄せた窓は、見えない枠の分だけ画面からはみ出している
        var work = ScreenOf(new Box { Left = place.X, Top = place.Y, Right = place.X + place.Width, Bottom = place.Y + place.Height }).Work;
        if (OnScreen(place.X + inset, place.Y + inset) && OnScreen(place.X + place.Width - inset, place.Y + inset)
            && place.Height <= work.Bottom - work.Top + slack) return place;
        var width = Math.Min(place.Width, work.Right - work.Left);
        var height = Math.Min(place.Height, work.Bottom - work.Top);
        return new WindowPlace(Math.Clamp(place.X, work.Left, work.Right - width), Math.Clamp(place.Y, work.Top, work.Bottom - height), width, height);
    }

    static bool OnScreen(int x, int y) => MonitorFromPoint(new ScreenPoint(x, y), 0) != IntPtr.Zero;

    static MonitorInfo ScreenOf(Box box)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromRect(box, NearestMonitor), ref info);
        return info;
    }

    const uint NearestMonitor = 2;

    [StructLayout(LayoutKind.Sequential)]
    struct Box
    {
        public int Left, Top, Right, Bottom;

        public readonly WindowPlace ToPlace() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Placement
    {
        public int Size, Flags, Show;
        public ScreenPoint Minimized, Maximized;
        public Box Normal;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MonitorInfo
    {
        public int Size;
        public Box Whole, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr window, out Box box);

    [DllImport("user32.dll")]
    static extern bool GetWindowPlacement(IntPtr window, ref Placement placement);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromRect(in Box box, uint otherwise);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(ScreenPoint point, uint otherwise);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
