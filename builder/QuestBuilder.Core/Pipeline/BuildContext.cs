using RepoQuest.Builder.Game;
using RepoQuest.Builder.Setup;

namespace RepoQuest.Builder.Pipeline;

public sealed class BuildOptions
{
    /// <summary>APK file name in the workspace's build folder, without .apk (Unity's APK; the universal one is named after it)</summary>
    public string ApkName { get; init; } = "REPO-Quest";
    /// <summary>Unity development build (-developmentBuild)</summary>
    public bool Development { get; init; }
    /// <summary>Profileable release build with IL2CPP symbols (-profiling)</summary>
    public bool Profiling { get; init; }
    public string VersionName { get; init; } = Platform.BuilderVersion;
    public int VersionCode { get; init; } = VersionCodeOf(Platform.BuilderVersion);
    /// <summary>Run every step even if its inputs did not change</summary>
    public bool Force { get; init; }
    /// <summary>Run only these steps (ids); null: all that are not up to date</summary>
    public IReadOnlySet<string>? Only { get; init; }
    /// <summary>
    /// The universal step runs (ovrport: one APK for Quest and Pico). False only for quick Quest test builds
    /// (QuestBuilder.Cli build --quest-only): the APK is then Unity's.
    /// </summary>
    public bool Universal { get; init; } = true;

    /// <summary>The APK Unity builds (Quest only)</summary>
    public string ApkPath(Workspace workspace) => Path.Combine(workspace.Build, ApkName + ".apk");

    /// <summary>The universal step's APK next to Unity's (REPO-Quest-1.5.0 -> REPO-VR-1.5.0)</summary>
    public string UniversalApkPath(Workspace workspace) => Path.Combine(workspace.Build, UniversalApkName(ApkName) + ".apk");

    /// <summary>The APK the build ends with: the universal one, or Unity's for a Quest-only test build</summary>
    public string FinalApkPath(Workspace workspace) => Universal ? UniversalApkPath(workspace) : ApkPath(workspace);

    public static string UniversalApkName(string apkName) =>
        apkName.Contains("Quest", StringComparison.Ordinal) ? apkName.Replace("Quest", "VR", StringComparison.Ordinal) : apkName + "-universal";

    /// <summary>Android versionCode of a version: 1.2.3 -> 10203 (always growing with releases; 0.0.0 -> 1)</summary>
    public static int VersionCodeOf(string version)
    {
        // Leading digits of each part: a test version like 1.5.2-test3 keeps its patch number (10502, not 10500, which
        // would be a downgrade from 1.5.2 and refused by Android when installed over it)
        var parts = version.Split('.')
            .Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out var n) ? n : 0)
            .Concat([0, 0, 0]).Take(3).ToArray();
        return Math.Max(1, parts[0] * 10000 + parts[1] * 100 + parts[2]);
    }
}

/// <summary>Everything a build step works with</summary>
public sealed class BuildContext
{
    public required Workspace Workspace { get; init; }
    public required Kit Kit { get; init; }
    public required GameInstall Game { get; init; }
    /// <summary>Set once Unity is installed (export and bake run without it)</summary>
    public required UnityInstall? Unity { get; set; }
    public required PythonEnv Python { get; init; }
    public required ToolLauncher Tools { get; init; }
    public required ThirdParty ThirdParty { get; init; }
    /// <summary>Java and ovrport, checked before Unity started (<see cref="Setup.UniversalPreparation"/>), or null</summary>
    public Setup.UniversalTools? UniversalTools { get; set; }
    public required BuildState State { get; init; }
    public required BuildOptions Options { get; init; }
    public required IBuildProgress Progress { get; init; }

    /// <summary>
    /// Hash of everything the project's assets come from (the game's export, the kit apart from its code, pinned
    /// downloads), set with the project step's stamp. When it matches the one the project and the last APK were made
    /// from, only code changed: the project step copies the code and Unity builds the scripts only.
    /// </summary>
    public string? ProjectAssets { get; set; }

    /// <summary>The step that is running (downloads report their progress under it)</summary>
    public string CurrentStep { get; set; } = "setup";

    /// <summary>Steps finished during this build (a second pass after Unity's installation does not report them again)</summary>
    public HashSet<string> FinishedThisBuild { get; } = new();

    public UnityInstall RequireUnity() =>
        Unity ?? throw new BuildException("Unity is not installed") { Code = "unity-missing" };

    public Task<ProcessResult> RunScriptAsync(string script, CancellationToken ct, params string[] args) =>
        Python.RunScriptAsync(this, script, args, ct);

    public void SaveState() => State.Save(Workspace.StatePath);
}
