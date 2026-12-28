using System.IO;

namespace AISalon.App;

/// <summary>托盘程序没有可见窗口，崩溃信息只能落到文件里。</summary>
internal static class AppLog
{
    private static readonly object Gate = new();

    public static string? LogPath { get; set; }

    public static void Write(string message)
    {
        var path = LogPath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
