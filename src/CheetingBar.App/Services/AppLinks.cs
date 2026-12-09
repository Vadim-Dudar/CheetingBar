using System.Diagnostics;

namespace CheetingBar.App.Services;

public static class AppLinks
{
    public const string AppVersion = "v1.0.1";
    public const string AuthorName = "Vadim Dudar";
    public const string AuthorHandle = "@Vadim-Dudar";
    public const string AuthorGitHubUrl = "https://github.com/Vadim-Dudar";
    public const string RepositoryUrl = "https://github.com/Vadim-Dudar/CheetingBar";
    public const string ReleasesUrl = "https://github.com/Vadim-Dudar/CheetingBar/releases";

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
