using System;
using System.IO;
using System.Reflection;

namespace AgentGrid;

// Who this instance is: which channel it was installed from, and which build it
// is. Both go in the title bar. Instances share one config -- the only thing that
// must never be shared is the build-token coordinator role, and that is enforced
// by a lock in BuildQueueService, not by keeping instances apart.
static class AppInfo
{
    // "stable", "dev", or "dev-build" for a bare `dotnet run`. deploy.ps1 writes
    // a `channel` file next to the exe naming the channel it installed.
    public static string Channel { get; private set; } = "dev-build";

    // "1.1.0+20260714-0930" -> "1.1.0 (20260714-0930)". The build stamp comes
    // from the csproj; two builds must never again be indistinguishable.
    public static string Version { get; } = FormatVersion(
        Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    public static void Init(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--channel", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                Channel = args[i + 1].Trim();
                return;
            }
        }

        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "channel");
            if (File.Exists(path))
            {
                var name = File.ReadAllText(path).Trim();
                if (name.Length > 0) Channel = name;
            }
        }
        catch { }
    }

    static string FormatVersion(string? informational)
    {
        if (string.IsNullOrEmpty(informational)) return "dev";
        var plus = informational.IndexOf('+');
        return plus < 0 ? informational : $"{informational[..plus]} ({informational[(plus + 1)..]})";
    }
}
