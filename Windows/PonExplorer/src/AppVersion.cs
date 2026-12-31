namespace PonExplorer;

// バージョンはここだけを直す。csproj の Version と同じ数字にすること
public static class AppVersion
{
    public const int Major = 1;
    public const int Minor = 0;
    public const int Patch = 0;

    public static string Text => $"v{Major}.{Minor}.{Patch}";
}
