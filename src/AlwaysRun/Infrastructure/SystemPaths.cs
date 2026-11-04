using System.IO;

namespace AlwaysRun.Infrastructure;

/// <summary>
/// Full paths to the Windows tools AlwaysRun launches. AlwaysRun runs elevated, so
/// these are never resolved through the application folder, current directory, or
/// PATH, where a planted copy could otherwise run with administrator rights.
/// </summary>
public static class SystemPaths
{
    public static string Cmd { get; } = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    public static string PowerShell { get; } =
        Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    public static string Schtasks { get; } = Path.Combine(Environment.SystemDirectory, "schtasks.exe");

    public static string Explorer { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
}
