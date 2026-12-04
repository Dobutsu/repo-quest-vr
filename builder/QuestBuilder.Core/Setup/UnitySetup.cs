using System.Globalization;
using System.Text.RegularExpressions;

namespace RepoQuest.Builder.Setup;

/// <summary>
/// Installs the exact editor the project needs (6000.3.17f1 with Android Build Support, its SDK/NDK and OpenJDK) with
/// Unity's command line (UnityCli), on Windows and macOS. Unity Hub is not needed: the CLI shares the Hub's editor
/// list and install path, so the Hub (if the player has one) sees the editor. The player has accepted the licenses in
/// the builder's consent dialog before this runs.
/// </summary>
public static partial class UnitySetup
{
    /// <summary>Space the editor with Android support takes (measured: ~15 GB) plus the download</summary>
    public const long EditorBytes = 20L << 30;

    public static async Task<UnityInstall> EnsureAsync(Workspace workspace, UnityVersion version, string cli,
        IProgress<(string Stage, double? Fraction, string? Detail)> progress, CancellationToken ct)
    {
        var existing = UnityInstall.Find(version.Version);
        if (existing is { HasAndroid: true })
            return existing;
        if (!Platform.IsWindows && !Platform.IsMac)
            throw new BuildException($"Install Unity {version.Version} with Android Build Support (SDK, NDK, OpenJDK) " +
                                     "in Unity Hub") { Code = "unity-missing" };

        // Editors go under Program Files on the system drive; if that is too full, onto the workspace's drive (the
        // install path, shared with Unity Hub, is put back afterwards)
        string? previousPath = null;
        var defaultRoot = UnityInstall.DefaultRoots(version.Version).First();
        // (Windows: on a Mac the default is /Applications on the only internal disk)
        if (Platform.IsWindows && existing is null && FreeBytes(defaultRoot) < EditorBytes)
        {
            previousPath = await UnityCli.InstallPathAsync(cli, ct);
            var target = Path.Combine(Path.GetPathRoot(workspace.Root)!, "Unity", "Hub", "Editor");
            Directory.CreateDirectory(target);
            await CheckedAsync(cli, ["install-path", "--set", target], null, ct);
        }

        ProcessResult result;
        try
        {
            progress.Report(("editor", null, null));
            // "android --child-modules": Android Build Support with OpenJDK and the SDK & NDK tools (their ids carry
            // versions that change between editors, e.g. android-open-jdk-17.0.9+9). --accept-eula: the player
            // accepted them in the consent dialog.
            string[] modules = ["--module", "android", "--child-modules", "--accept-eula"];
            string[] arguments = existing is null
                ? ["install", version.Version, "--changeset", version.Changeset, .. modules]
                : ["install-modules", "--editor-version", version.Version, .. EditorFolder(existing, version), .. modules];
            // The exit code is not the whole answer: what counts is what is installed afterwards
            result = await UnityCli.RunAsync(cli, arguments, line => ReportLine(line, progress), ct);
        }
        finally
        {
            if (previousPath is { Length: > 0 })
                await UnityCli.RunAsync(cli, ["install-path", "--set", previousPath], null, CancellationToken.None);
        }

        var installed = UnityInstall.Find(version.Version);
        if (installed is null)
            throw new BuildException($"Unity's installer did not install Unity {version.Version} with Android support. " +
                                     "Install it in Unity Hub (Installs → Install Editor → Archive) and try again.",
                    $"exit code {result.ExitCode}\n{result.TailText}")
                { Code = "unity-install-failed" };
        if (!installed.HasAndroid)
        {
            // Seen in a report: the Hub lists every Android module as installed while folders are missing from disk
            // (an interrupted install, an antivirus); only a reinstall gets them back
            var missing = string.Join("\n", installed.MissingAndroidParts());
            throw new BuildException($"Unity {version.Version} is installed, but parts of its Android Build Support are " +
                                     "missing although Unity Hub lists them. In Unity Hub open Installs, click ⚙ next " +
                                     $"to {version.Version}, choose Uninstall, then start the build again: it installs " +
                                     "Unity anew.",
                    $"{installed.Root}\nmissing:\n{missing}\nexit code {result.ExitCode}\n{result.TailText}")
                { Code = "unity-android-incomplete" };
        }
        return installed;
    }

    /// <summary>--download-directory for install-modules: the folder that holds the editor's version folder, so an
    /// editor the Hub does not list gets its modules too (a differently named folder is left to the Hub's list)</summary>
    private static string[] EditorFolder(UnityInstall existing, UnityVersion version) =>
        Path.GetFileName(existing.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) == version.Version
            ? ["--download-directory", Path.GetDirectoryName(existing.Root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!]
            : [];

    private static async Task<ProcessResult> CheckedAsync(string cli, string[] arguments, Action<string>? onLine,
        CancellationToken ct)
    {
        var result = await UnityCli.RunAsync(cli, arguments, onLine, ct);
        if (result.ExitCode != 0)
            throw new BuildException("Unity's installer failed", $"unity {string.Join(' ', arguments)}: exit code " +
                                                                 $"{result.ExitCode}\n{result.TailText}")
                { Code = "unity-install-failed" };
        return result;
    }

    /// <summary>The installer's output: download/install lines with percentages where it prints them ("0.00%", with a
    /// point whatever the system's language)</summary>
    private static void ReportLine(string line, IProgress<(string Stage, double? Fraction, string? Detail)> progress)
    {
        var percent = PercentRegex().Match(line);
        var stage = line.Contains("nstall", StringComparison.Ordinal) ? "editor-install" : "editor";
        progress.Report((stage, percent.Success ? double.Parse(percent.Groups[1].Value, CultureInfo.InvariantCulture) / 100 : null,
            line.Length > 80 ? line[..80] : line));
    }

    private static long FreeBytes(string path)
    {
        try
        {
            return FileOps.FreeSpace(path);
        }
        catch (Exception)
        {
            return long.MaxValue;
        }
    }

    [GeneratedRegex(@"(\d{1,3}(?:\.\d+)?)\s*%")]
    private static partial Regex PercentRegex();
}
