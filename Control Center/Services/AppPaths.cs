using System.IO;

namespace WolfServers.ControlCenter.Services;

public static class AppPaths
{
    public static string DesktopDirectory { get; } =
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

    public static string RootDirectory { get; } =
        Path.Combine(DesktopDirectory, "WolfServers");

    public static string ControlCenterDirectory { get; } =
        Path.Combine(RootDirectory, "Control Center");

    public static string StorageDirectory { get; } =
        Path.Combine(RootDirectory, "Storage");

    public static string DataDirectory { get; } =
        Path.Combine(StorageDirectory, "Data");

    public static string ServersDirectory { get; } =
        Path.Combine(StorageDirectory, "Server");

    public static string JdksDirectory { get; } =
        Path.Combine(RootDirectory, "JDKS");

    public static string LogsDirectory { get; } =
        Path.Combine(RootDirectory, "Logs");

    public static string ServersIndexFile { get; } =
        Path.Combine(DataDirectory, "servers.json");

    public static string ApplicationLogFile { get; } =
        Path.Combine(LogsDirectory, "control-center.log");

    public static string CacheDirectory { get; } =
        Path.Combine(DataDirectory, "Cache");

    public static string TemporaryDirectory { get; } =
        Path.Combine(StorageDirectory, "Temp");

    public static string ToolsDirectory { get; } =
        Path.Combine(StorageDirectory, "Tools");

    public static string BackupsDirectory { get; } =
        Path.Combine(StorageDirectory, "Backups");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ControlCenterDirectory);
        Directory.CreateDirectory(StorageDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(TemporaryDirectory);
        Directory.CreateDirectory(ToolsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(ServersDirectory);
        Directory.CreateDirectory(JdksDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
