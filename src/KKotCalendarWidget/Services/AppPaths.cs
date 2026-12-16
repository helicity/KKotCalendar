using System;
using System.IO;

namespace KKotCalendarWidget.Services;

public static class AppPaths
{
    public static string DefaultAppDataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KKotCalendarWidget");

    public static string SettingsFilePath => Path.Combine(DefaultAppDataDirectory, "settings.json");
    public static string CacheFilePath => Path.Combine(DefaultAppDataDirectory, "cache.json");
    public static string TokenDirectoryPath => Path.Combine(DefaultAppDataDirectory, "tokens");
    public static string DefaultCredentialsFilePath => Path.Combine(DefaultAppDataDirectory, "credentials.json");
}
