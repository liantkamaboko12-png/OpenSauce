namespace OpenSauce.Localization;

public sealed record LocaleText(
    string Code,
    string Services,
    string Manifest,
    string Logs,
    string Start,
    string Restart,
    string Stop,
    string Refresh,
    string Save,
    string AllServices,
    string Target,
    string Pid,
    string Attempt,
    string Failures,
    string Health,
    string Healthy,
    string Unhealthy,
    string Unmonitored,
    string Saved,
    string StartRequested,
    string RestartRequested,
    string StopRequested);

public static class Locale
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".config",
        "opensauce");

    public static string FilePath => Path.Combine(DirectoryPath, "locale");

    public static string Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var value = File.ReadAllText(FilePath).Trim().ToLowerInvariant();
                if (value is "ja" or "us")
                    return value;
            }
        }
        catch { }
        return "us";
    }

    public static void Save(string code)
    {
        if (code is not ("ja" or "us"))
            throw new ArgumentException("Locale must be ja or us.");
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(FilePath, code);
    }

    public static LocaleText Text(string code) =>
        code == "ja"
            ? new LocaleText("ja", "サービス", "マニフェスト", "ログ", "開始", "再起動", "停止", "更新",
                "検証して保存", "全サービス", "目標", "PID", "試行", "失敗", "ヘルス", "正常", "異常",
                "監視なし", "保存・検証しました",
                "開始を要求しました", "再起動を要求しました", "停止を要求しました")
            : new LocaleText("us", "Services", "Manifest", "Logs", "Start", "Restart", "Stop", "Refresh",
                "Validate & Save", "All services", "Target", "PID", "Attempt", "Failures", "Health",
                "Healthy", "Unhealthy", "Not monitored", "Saved and validated",
                "Start requested", "Restart requested", "Stop requested");
}
