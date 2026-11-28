using System;
using System.IO;

namespace TouchLock;

public static class Logger
{
    private static readonly object Gate = new();
    private static readonly string Path = System.IO.Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "touchlock.log");

    public static void Log(string message)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
        lock (Gate)
        {
            try { File.AppendAllText(Path, line + Environment.NewLine); } catch { }
        }
        System.Diagnostics.Debug.WriteLine(line);
    }
}
