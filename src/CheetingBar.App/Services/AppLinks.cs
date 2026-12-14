using System.Diagnostics;
using System.Reflection;

namespace CheetingBar.App.Services;

public static class AppLinks
{
    public static string AppVersion { get; } = ResolveAppVersion();
    public static string SettingsHeaderTitle => $"Налаштування CheetingBar · Pure Cloud API ({AppVersion})";
    public static string AboutHeaderTitle => $"Про програму · CheetingBar {AppVersion}";

    public const string AuthorName = "Vadim Dudar";
    public const string AuthorHandle = "@Vadim-Dudar";
    public const string AuthorGitHubUrl = "https://github.com/Vadim-Dudar";
    public const string RepositoryUrl = "https://github.com/Vadim-Dudar/CheetingBar";
    public const string ReleasesUrl = "https://github.com/Vadim-Dudar/CheetingBar/releases";

    private static string ResolveAppVersion()
    {
        var assembly = Assembly.GetExecutingAssembly();
        var infoVersion = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(infoVersion))
        {
            var plusIndex = infoVersion.IndexOf('+');
            var clean = (plusIndex >= 0 ? infoVersion[..plusIndex] : infoVersion).Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(clean))
            {
                return $"v{clean}";
            }
        }

        var v = assembly.GetName().Version;
        return v is not null
            ? $"v{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}"
            : "v0.0.0";
    }

    public static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch errors when no browser handler is available.
        }
    }
}
