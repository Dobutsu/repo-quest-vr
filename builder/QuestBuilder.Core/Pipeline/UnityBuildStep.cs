using System.Text;
using System.Text.RegularExpressions;
using RepoQuest.Builder.Setup;

namespace RepoQuest.Builder.Pipeline;

/// <summary>
/// Imports the project and builds the APK in two editor runs (RepoQuest.Editor.QuestBuild.Prepare and .BuildApk):
/// settings changes schedule a domain reload, and BuildPlayer refuses to run until it has happened.
/// </summary>
public sealed partial class UnityBuildStep : BuildStep
{
    /// <summary>The APK build without earlier builds to go by: a new Library compiles every shader (measured on an
    /// M-series Mac: ~35 minutes for the first build, ~20 for later ones)</summary>
    private const double FirstBuildMinutes = 35;
    private const double DefaultBuildMinutes = 20;

    public override string Id => "unity";

    /// <summary>state.json: the assets stamp (<see cref="BuildContext.ProjectAssets"/>) of the last APK Unity built</summary>
    public const string AssetsKey = "unity-assets";

    public override string Stamp(BuildContext context, IReadOnlyDictionary<string, string> earlierStamps)
    {
        var options = context.Options;
        return Hashing.Combine(Id, earlierStamps.GetValueOrDefault("project"), options.VersionName,
            options.VersionCode.ToString(), options.Development.ToString(), options.Profiling.ToString(),
            options.ApkPath(context.Workspace));
    }

    public override bool ResultExists(BuildContext context) => File.Exists(context.Options.ApkPath(context.Workspace));

    public override async Task RunAsync(BuildContext context, CancellationToken ct)
    {
        var unity = context.RequireUnity();
        var workspace = context.Workspace;
        var options = context.Options;
        Directory.CreateDirectory(workspace.Build);
        Directory.CreateDirectory(workspace.Logs);

        // Import artifacts made before the game assembly was renamed (Assembly-CSharp -> REPO.Game) kept their
        // MonoBehaviours without data. A Library that predates the builder gets those assets reimported once; a new
        // Library is made after the rename and needs nothing
        var freshLibrary = !Directory.Exists(workspace.Library);
        var reimportList = freshLibrary || File.Exists(workspace.ReimportMarker) ? null : WriteReimportList(workspace);

        var prepareLog = Path.Combine(workspace.Logs, "unity-prepare.log");
        string[] prepare =
        [
            "-batchmode", "-timestamps", "-projectPath", workspace.Project, "-buildTarget", "Android",
            "-executeMethod", "RepoQuest.Editor.QuestBuild.Prepare",
            "-addressablesEntries", workspace.AddressablesEntries,
            .. reimportList is null ? Array.Empty<string>() : ["-reimportList", reimportList],
            "-logFile", prepareLog,
        ];
        var expectedImports = freshLibrary ? CountAssets(workspace.Project) : 0;
        await RunUnityAsync(context, unity, prepare, prepareLog, new ImportProgress(this, context, expectedImports), ct);
        if (freshLibrary || (reimportList is not null && File.ReadAllText(prepareLog).Contains("[QuestBuild] reimporting")))
            FileOps.WriteText(workspace.ReimportMarker, "");

        var apk = options.ApkPath(workspace);
        var state = context.State;
        QuoteSdkManagerPaths(unity);
        // Scripts only when the last APK was built from the same assets and Unity's build folder still has its data
        var scriptsOnly = !options.Force && context.ProjectAssets is { } assets &&
                          state.Stamps.GetValueOrDefault(AssetsKey) == assets && Directory.Exists(GradleProjects(workspace));
        if (scriptsOnly)
        {
            Log.Info("unity: same assets as the last APK, building the scripts only");
            var started = DateTime.UtcNow;
            try
            {
                await BuildApkAsync(context, unity, apk, scriptsOnly: true, ExpectedBuildTime(state.UnityScriptsOnlyDurations,
                    TimeSpan.FromMinutes(DefaultBuildMinutes / 2)), ct);
                AddDuration(state.UnityScriptsOnlyDurations, started);
            }
            catch (BuildException e)
            {
                // Whatever the reason, a full build is what the player would have had without this shortcut
                Log.Warn($"the scripts-only build failed ({e.Message}); building everything");
                scriptsOnly = false;
            }
        }
        if (!scriptsOnly)
        {
            // Until it succeeds, Unity's build folder matches no assets
            state.Stamps.Remove(AssetsKey);
            context.SaveState();
            ClearMergedAssets(workspace);
            ClearGradleTransforms(workspace);
            var started = DateTime.UtcNow;
            await BuildApkAsync(context, unity, apk, scriptsOnly: false, freshLibrary
                ? TimeSpan.FromMinutes(FirstBuildMinutes)
                : ExpectedBuildTime(state.UnityBuildDurations, TimeSpan.FromMinutes(DefaultBuildMinutes)), ct);
            // A first build (every shader compiled) says little about the next ones
            if (!freshLibrary)
                AddDuration(state.UnityBuildDurations, started);
        }
        if (context.ProjectAssets is not null)
            state.Stamps[AssetsKey] = context.ProjectAssets;
        state.LastApk = apk;
        state.LastApkHeadset = "quest";
        state.LastApkVersion = options.VersionName;
        state.LastApkGame = context.Game.AssemblyHash();
        state.LastApkTime = DateTime.Now;
        context.SaveState();
    }

    /// <summary>
    /// The Android build lists SDK components with sdkmanager, whose shell script (cmdline-tools 16.0) leaves its own
    /// folder unquoted: from an editor in a folder with a space ("/Volumes/Time Machine/...") java takes the rest of
    /// the path for its main class and the build stops at "Failed to update Android SDK package list". The Windows .bat
    /// quotes it already
    /// </summary>
    private static void QuoteSdkManagerPaths(UnityInstall unity)
    {
        var tools = Path.Combine(unity.AndroidPlayer, "SDK", "cmdline-tools");
        if (Platform.IsWindows || !Directory.Exists(tools))
            return;
        foreach (var script in Directory.EnumerateFiles(tools, "sdkmanager", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(script);
            var quoted = text
                .Replace("DEFAULT_JVM_OPTS='-Dcom.android.sdklib.toolsdir=$APP_HOME'",
                    "DEFAULT_JVM_OPTS='\"-Dcom.android.sdklib.toolsdir=$APP_HOME\"'")
                .Replace("$($JAVACMD -version", "$(\"$JAVACMD\" -version");
            if (quoted == text)
                continue;
            File.WriteAllText(script, quoted);
            Log.Info($"quoted the paths in {script}");
        }
    }

    /// <summary>
    /// Gradle merges the exported assets (~20 000 files) into unityLibrary/build/intermediates/assets incrementally.
    /// When a new game version changes many of them, the merge removes the old files and fails with "Too many open
    /// files" (the Android Gradle plugin's MergedAssetWriter.removeEmptyParents leaves a directory stream open per
    /// folder), after the whole IL2CPP build (b28, game 0.5.1). Without the earlier merge Gradle copies everything,
    /// which costs a few minutes; code-only builds (scripts/codebuild.sh) keep it.
    /// The launcher module merges the same assets again from unityLibrary's: left there, its merge failed the same way
    /// on the Mac (builder 1.5.0, game 0.5.2 -> 0.5.4), so every module's merge goes.
    /// </summary>
    internal static void ClearMergedAssets(Workspace workspace)
    {
        var projects = Path.Combine(workspace.Library, "Bee", "Android", "Prj");
        if (!Directory.Exists(projects))
            return;
        foreach (var backend in Directory.EnumerateDirectories(projects))
        {
            var gradle = Path.Combine(backend, "Gradle");
            if (!Directory.Exists(gradle))
                continue;
            foreach (var module in Directory.EnumerateDirectories(gradle))
            {
                var intermediates = Path.Combine(module, "build", "intermediates");
                var merged = Path.Combine(intermediates, "assets");
                if (!Directory.Exists(merged))
                    continue;
                Log.Info($"clearing Gradle's merged assets: {merged}");
                FileOps.DeleteDirectory(merged);
                // The merge's own record of what it wrote, which would otherwise make it incremental again
                FileOps.DeleteDirectory(Path.Combine(intermediates, "incremental", "mergeReleaseAssets"));
                FileOps.DeleteDirectory(Path.Combine(intermediates, "incremental", "mergeDebugAssets"));
            }
        }
    }

    /// <summary>
    /// The transforms in Gradle's cache: each APK build adds a ~2 GB one of the game's assets, which Gradle keeps for 7
    /// days and no later build reuses (the assets differ). Removed before each build, so the cache stays the size of one
    /// </summary>
    private static void ClearGradleTransforms(Workspace workspace)
    {
        var caches = Path.Combine(workspace.Tools, "gradle", "caches");
        if (!Directory.Exists(caches))
            return;
        foreach (var version in Directory.EnumerateDirectories(caches))
        {
            var transforms = Path.Combine(version, "transforms");
            if (!Directory.Exists(transforms))
                continue;
            Log.Info($"clearing Gradle's transforms: {transforms}");
            FileOps.DeleteDirectory(transforms);
        }
    }

    /// <summary>Assets that use game scripts (prefabs, assets, controllers referencing REPO.Game*.dll)</summary>
    private static string WriteReimportList(Workspace workspace)
    {
        var plugins = Path.Combine(workspace.Project, "Assets", "Plugins");
        var guids = Directory.EnumerateFiles(plugins, "REPO.Game*.dll.meta")
            .Select(meta => GuidRegex().Match(File.ReadAllText(meta)).Groups[1].Value)
            .Where(g => g.Length > 0).ToList();
        var assets = Path.Combine(workspace.Project, "Assets");
        var paths = Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".prefab") || f.EndsWith(".asset") || f.EndsWith(".controller"))
            .Where(f =>
            {
                var text = File.ReadAllText(f);
                return guids.Any(g => text.Contains("guid: " + g, StringComparison.Ordinal));
            })
            .Select(f => Path.GetRelativePath(workspace.Project, f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToList();
        var list = Path.Combine(workspace.Logs, "unity-reimport.txt");
        FileOps.WriteText(list, string.Join('\n', paths) + (paths.Count > 0 ? "\n" : ""));
        Log.Info($"reimporting {paths.Count} assets that use game scripts (once per Library)");
        return list;
    }

    /// <summary>What a first import logs: "Start importing" comes about 1.5 times per asset (measured: 22,571 lines
    /// for 14,734 assets)</summary>
    private static int CountAssets(string project) =>
        Directory.EnumerateFiles(Path.Combine(project, "Assets"), "*.meta", SearchOption.AllDirectories).Count() * 3 / 2;

    /// <summary>The median of earlier durations</summary>
    private static TimeSpan ExpectedBuildTime(List<int> durations, TimeSpan fallback)
    {
        if (durations.Count == 0)
            return fallback;
        var sorted = durations.Order().ToList();
        return TimeSpan.FromSeconds(sorted[(sorted.Count - 1) / 2]);
    }

    private static void AddDuration(List<int> durations, DateTime started)
    {
        durations.Add((int)(DateTime.UtcNow - started).TotalSeconds);
        if (durations.Count > 10)
            durations.RemoveAt(0);
    }

    /// <summary>Unity's Gradle projects of the last APK build (Library/Bee/Android/Prj): a scripts-only build reuses their data</summary>
    private static string GradleProjects(Workspace workspace) => Path.Combine(workspace.Library, "Bee", "Android", "Prj");

    /// <summary>QuestBuild.BuildApk; <paramref name="scriptsOnly"/>: Unity's BuildScriptsOnly, the rest from the last build</summary>
    private async Task BuildApkAsync(BuildContext context, UnityInstall unity, string apk, bool scriptsOnly,
        TimeSpan expected, CancellationToken ct)
    {
        var workspace = context.Workspace;
        var options = context.Options;
        var buildLog = Path.Combine(workspace.Logs, scriptsOnly ? "unity-build-scripts.log" : "unity-build.log");
        string[] build =
        [
            "-batchmode", "-timestamps", "-projectPath", workspace.Project, "-buildTarget", "Android",
            "-executeMethod", "RepoQuest.Editor.QuestBuild.BuildApk",
            "-apkPath", apk,
            "-versionName", options.VersionName,
            "-versionCode", options.VersionCode.ToString(),
            .. scriptsOnly ? new[] { "-scriptsOnly" } : [],
            .. options.Development ? new[] { "-developmentBuild" } : [],
            .. options.Profiling ? new[] { "-profiling" } : [],
            "-logFile", buildLog,
        ];
        // An APK left from before must not pass for this build's
        FileOps.DeleteFile(apk);
        await RunUnityAsync(context, unity, build, buildLog, new BuildProgress(this, context, expected), ct);
        var log = File.ReadAllText(buildLog);
        foreach (var line in log.Split('\n').Select(WithoutTimestamp).Where(l => l.StartsWith("[QuestBuild]", StringComparison.Ordinal)))
            Log.Info(line.TrimEnd());
        if (!log.Contains("[QuestBuild] result: Succeeded") || !File.Exists(apk))
            throw Failure(buildLog, "The APK build failed");
    }

    /// <summary>
    /// On Windows the editor starts on DirectX 11: on an integrated GPU the editor on DirectX 12 stalled the build, and
    /// removing DX12 from the Windows Graphics APIs fixed it for the reporter (issue #4). The Android build doesn't
    /// use the editor's graphics API
    /// </summary>
    private async Task RunUnityAsync(BuildContext context, UnityInstall unity, string[] args, string logFile,
        IUnityLogWatcher watcher, CancellationToken ct)
    {
        FileOps.DeleteFile(logFile);
        using var stopTail = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tail = TailAsync(logFile, watcher, (line, quiet) => ReportActivity(context, line, quiet), stopTail.Token);
        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(new ProcessSpec
            {
                FileName = unity.Executable,
                Arguments = Platform.IsWindows ? ["-force-d3d11", .. args] : args,
                Environment = UnityEnvironment(context.Workspace),
                LogPrefix = "[unity] ",
            }, ct: ct);
        }
        finally
        {
            await stopTail.CancelAsync();
            try
            {
                await tail;
            }
            catch (OperationCanceledException)
            {
            }
        }
        if (result.ExitCode != 0)
            throw Failure(logFile, $"Unity stopped with an error (exit code {result.ExitCode})");
    }

    /// <summary>
    /// Gradle's cache inside the workspace: every build leaves a ~2 GB transform of the game's assets there, kept for 7
    /// days, which in ~/.gradle filled the system disk (25 builds, 49 GB); in the workspace it goes with it.
    /// Windows: the temp folder too. Under a user name with non-Latin letters (C:\Users\Пользователь) the Android tools
    /// (aapt2, the NDK) fail on their own paths; the workspace path is ASCII.
    /// </summary>
    private static Dictionary<string, string?> UnityEnvironment(Workspace workspace)
    {
        var environment = new Dictionary<string, string?>();
        var gradle = Path.Combine(workspace.Tools, "gradle");
        Directory.CreateDirectory(gradle);
        environment["GRADLE_USER_HOME"] = gradle;
        if (!Platform.IsWindows)
            return environment;
        var temp = Path.Combine(workspace.Tools, "tmp");
        Directory.CreateDirectory(temp);
        environment["TEMP"] = temp;
        environment["TMP"] = temp;
        return environment;
    }

    /// <summary>The longest log line shown as activity: Unity's lines can hold whole command lines</summary>
    private const int ActivityLineLength = 200;

    /// <summary>
    /// Feeds new lines of the Unity log to the progress watcher until stopped, and reports the latest line with the
    /// time since it every second: Unity can stay quiet for long (IL2CPP and Gradle, up to 36 minutes on an M-series
    /// Mac), and a player should be able to tell that from a freeze
    /// </summary>
    internal static async Task TailAsync(string path, IUnityLogWatcher watcher, Action<string, TimeSpan> activity,
        CancellationToken ct)
    {
        string? lastLine = null;
        var lastLineTime = DateTime.UtcNow;
        long position = 0;
        var partial = new StringBuilder();
        var buffer = new byte[1 << 16];
        while (true)
        {
            await Task.Delay(1000, ct);
            if (!File.Exists(path))
                continue;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < position)
                position = 0;  // the editor started a new log
            stream.Position = position;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                position += read;
                partial.Append(Encoding.UTF8.GetString(buffer, 0, read));
                var text = partial.ToString();
                var lastNewline = text.LastIndexOf('\n');
                if (lastNewline < 0)
                    continue;
                foreach (var raw in text[..lastNewline].Split('\n'))
                {
                    var line = WithoutTimestamp(raw.TrimEnd('\r'));
                    watcher.OnLine(line);
                    if (line.Trim() is { Length: > 0 } shown)
                    {
                        lastLine = shown.Length > ActivityLineLength ? shown[..ActivityLineLength] + "…" : shown;
                        lastLineTime = DateTime.UtcNow;
                    }
                }
                partial.Clear().Append(text[(lastNewline + 1)..]);
            }
            watcher.OnTick();
            if (lastLine is not null)
                activity(lastLine, DateTime.UtcNow - lastLineTime);
        }
    }

    /// <summary>A failure with the editor's own explanation where we recognize it</summary>
    private static BuildException Failure(string logFile, string fallback)
    {
        var log = File.Exists(logFile) ? File.ReadAllText(logFile) : "";
        var errors = string.Join('\n', log.Split('\n')
            .Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) || l.Contains("[QuestBuild]") ||
                        l.Contains("Exception", StringComparison.Ordinal))
            .TakeLast(40));
        var details = $"{logFile}\n{errors}";
        if (Regex.IsMatch(log, @"No valid Unity Editor license|License is not active|Licensing::Module(?!.*Access token is unavailable).*(?:error|failed)|Unity Editor license.*not found", RegexOptions.IgnoreCase))
            return new BuildException("Unity has no license: sign in to Unity Hub and add a free Personal license", details) { Code = "unity-license" };
        if (Regex.IsMatch(log, @"No space left on device|There is not enough space on the disk|ERROR_DISK_FULL", RegexOptions.IgnoreCase))
            return new BuildException("The disk is full", details) { Code = "disk-full" };
        // Before the Android check: a Gradle failure prints thousands of lines, among them "Android SDK" somewhere and
        // "not found" somewhere else, which the old whole-log check took for a missing module (builder 1.4.0 on a Mac)
        if (log.Contains("Too many open files", StringComparison.Ordinal))
            return new BuildException("Gradle ran out of open files", details) { Code = "gradle-files" };
        // Both on one line: "Android SDK not found", "Unable to locate Android SDK", "JDK not found"
        if (Regex.IsMatch(log, @"(?:Android SDK|Android NDK|JDK)[^\n]*not found|Unable to (?:find|locate) (?:the )?Android (?:SDK|NDK)",
                RegexOptions.IgnoreCase))
            return new BuildException("Unity's Android Build Support is incomplete", details) { Code = "unity-android" };
        if (log.Contains("Scripts have compiler errors", StringComparison.Ordinal))
            return new BuildException("The project's scripts do not compile", details) { Code = "unity-compile" };
        return new BuildException(fallback, details) { Code = "unity-failed" };
    }

    [GeneratedRegex(@"guid: ([0-9a-f]{32})")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"^\[ *(\d+)/(\d+) ")]
    internal static partial Regex BeeStepRegex();

    /// <summary>The editor runs with -timestamps, so every log line reads `2026-10-09T22:21:38.161Z|0x0203493f80|...`:
    /// the times show where a slow build spends them; the line parsing looks past them</summary>
    internal static string WithoutTimestamp(string line) => TimestampRegex().Replace(line, "", 1);

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT[\d:.]+Z\|0x[0-9A-Fa-f]+\|")]
    private static partial Regex TimestampRegex();

    internal interface IUnityLogWatcher
    {
        void OnLine(string line);
        void OnTick();
    }

    /// <summary>The Prepare run: on a new Library, assets imported out of all in the project</summary>
    private sealed class ImportProgress(UnityBuildStep step, BuildContext context, int expected) : IUnityLogWatcher
    {
        private int imported;

        public void OnLine(string line)
        {
            if (line.StartsWith("Start importing ", StringComparison.Ordinal))
                imported++;
        }

        public void OnTick() => step.Report(context,
            expected > 0 ? Math.Min(0.99, imported / (double)expected) : null, "import",
            imported > 0 ? imported.ToString() : null);
    }

    /// <summary>The BuildApk run: its stage from the log, the fraction from the time earlier builds took</summary>
    private sealed class BuildProgress(UnityBuildStep step, BuildContext context, TimeSpan expected) : IUnityLogWatcher
    {
        private readonly DateTime started = DateTime.UtcNow;
        private string stage = "scripts";
        private string? detail;
        private int shaders;

        public void OnLine(string line)
        {
            if (line.StartsWith("[QuestBuild] building", StringComparison.Ordinal))
            {
                stage = "scenes";
            }
            else if (line.StartsWith("Compiling shader ", StringComparison.Ordinal) && stage is "scenes" or "shaders")
            {
                stage = "shaders";
                detail = (++shaders).ToString();
            }
            else if (BeeStepRegex().Match(line) is { Success: true } bee && int.Parse(bee.Groups[2].Value) >= 2000)
            {
                // Script compilation also counts steps (a few hundred); IL2CPP + C++ is the run with thousands
                stage = "il2cpp";
                detail = $"{bee.Groups[1].Value}/{bee.Groups[2].Value}";
            }
            else if (line.Contains("> Task :", StringComparison.Ordinal) || line.Contains("Starting a Gradle Daemon", StringComparison.Ordinal))
            {
                stage = "gradle";
                detail = null;
            }
        }

        public void OnTick()
        {
            var fraction = Math.Min(0.99, (DateTime.UtcNow - started) / expected);
            step.Report(context, fraction, stage, detail);
        }
    }
}
