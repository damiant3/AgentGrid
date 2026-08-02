using System;
using System.IO;
using System.Linq;

namespace AgentGrid.Services;

// Promoting the dev channel into stable, from inside the app. The two channels
// are siblings under one install root, so a dev build can find stable without
// the source tree, a script, or a console -- which is the point: the promote
// has to be reachable from the window you just smoke-tested in.
//
// Same trick deploy.ps1 uses: Windows will not let you overwrite a running exe,
// but it WILL let you rename one. An in-use file in stable is renamed into
// _old\ and the new one copied into its place, so this works whether stable is
// running or not; a running stable keeps its build until it is relaunched.
static class Promote
{
    public static string InstallRoot =>
        Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))?.FullName ?? "";

    public static string StableDir => Path.Combine(InstallRoot, "stable");
    public static string StableExe => Path.Combine(StableDir, "AgentGrid.exe");

    // Only a deployed dev install may promote. A `dotnet run` build is channel
    // "dev-build" and has no stable sibling to promote into.
    public static bool CanPromote =>
        AppInfo.Channel == "dev" && File.Exists(Path.Combine(AppContext.BaseDirectory, "AgentGrid.exe"));

    // Returns the directory the previous stable was archived to, so the human is
    // told where the rollback lives.
    public static string Run()
    {
        var from = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var oldDir = Path.Combine(InstallRoot, "_old");
        var archive = Path.Combine(oldDir, $"stable-{DateTime.Now:yyyyMMdd-HHmm}");

        Directory.CreateDirectory(StableDir);

        // Archive the outgoing stable whole, so a bad promote is one folder copy
        // away from undone. Locked files simply cannot be read here; skip them --
        // they are the ones a running stable is still using, and the archive is a
        // convenience, not the safety mechanism.
        Directory.CreateDirectory(archive);
        foreach (var file in Directory.GetFiles(StableDir))
        {
            try { File.Copy(file, Path.Combine(archive, Path.GetFileName(file)), overwrite: true); }
            catch (IOException) { }
        }

        foreach (var src in Directory.GetFiles(from))
        {
            var dst = Path.Combine(StableDir, Path.GetFileName(src));
            try
            {
                File.Copy(src, dst, overwrite: true);
            }
            catch (IOException)
            {
                // In use by a running stable. Rename it aside and copy over it;
                // the running process keeps its open handle and is undisturbed.
                Directory.CreateDirectory(oldDir);
                var parked = Path.Combine(oldDir,
                    $"{Path.GetFileName(src)}.{Guid.NewGuid().ToString("N")[..6]}");
                File.Move(dst, parked, overwrite: true);
                File.Copy(src, dst, overwrite: true);
            }
        }

        // The bytes came from dev; the install is stable and must say so.
        File.WriteAllText(Path.Combine(StableDir, "channel"), "stable");

        return archive;
    }

    // A relaunch is only safe when this is the only AgentGrid running: otherwise
    // it would start a SECOND stable alongside the live one.
    public static bool IsOnlyInstance =>
        System.Diagnostics.Process.GetProcessesByName("AgentGrid").Length <= 1;
}
