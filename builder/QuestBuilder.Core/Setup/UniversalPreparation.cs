using System.Text.Json;
using RepoQuest.Builder.Pipeline;

namespace RepoQuest.Builder.Setup;

/// <summary>
/// Gets what the universal step needs ready before Unity starts: Java, ovrport and its OpenXR loader release. Any of
/// them failing (a blocked download, an incomplete extraction) used to stop the build after an hour of Unity; now it
/// stops in seconds, before the export (issue #9; idea and first version by EviLinArm, PR #10). Only for a universal
/// APK: a Quest-only build does not need them.
/// </summary>
public static class UniversalPreparation
{
    public const string StepId = "universal-setup";

    /// <summary>The loaders ovrport puts into the APK (patch_copy_libraries), one per headset maker</summary>
    private static readonly string[] Loaders = ["libopenxr_loader.so", "libopenxr_loader_meta.so", "libopenxr_loader_pico.so"];

    public static async Task<UniversalTools> EnsureAsync(Workspace workspace, Kit kit, IBuildProgress progress,
        CancellationToken ct)
    {
        workspace.Create();
        var stage = "java";
        var thirdParty = new ThirdParty(workspace, kit)
        {
            Progress = new Progress<(string Name, DownloadProgress Progress)>(p =>
            {
                if (p.Progress.Total is > 0 and var total)
                    progress.StepProgress(StepId, (double)p.Progress.Done / total, stage,
                        $"{p.Name} {p.Progress.Done >> 20}/{total >> 20} MB");
            }),
        };

        progress.StepStarted(StepId);
        try
        {
            ct.ThrowIfCancellationRequested();
            progress.StepProgress(StepId, null, stage);
            var java = await thirdParty.JavaAsync(ct);
            await ProcessRunner.RunCheckedAsync(new ProcessSpec
            {
                FileName = java, Arguments = ["-version"], LogPrefix = "[universal-setup] ",
            }, "Java does not start", ct: ct);

            stage = "ovrport";
            progress.StepProgress(StepId, null, stage);
            var jar = await thirdParty.OvrportJarAsync(ct);

            stage = "openxr";
            progress.StepProgress(StepId, null, stage);
            if (!LibrariesReady(workspace.Ovrport, UniversalStep.Instance))
                await InstallAsync(workspace, java, jar, ct);

            progress.StepFinished(StepId, StepStatus.Done);
            return new UniversalTools(java, jar);
        }
        catch (OperationCanceledException)
        {
            progress.StepFinished(StepId, StepStatus.Cancelled);
            throw;
        }
        catch (Exception e)
        {
            progress.StepFinished(StepId, StepStatus.Failed);
            throw new BuildException($"Could not prepare {stage} for the Quest and Pico APK: {e.Message}",
                $"{(e as BuildException)?.Details}\n{Log.FilePath ?? Path.Combine(workspace.Logs, "builder.log")}", e)
                { Code = $"universal-setup-{stage}" };
        }
    }

    /// <summary>ovrport install: the loader release, into the same workspace the universal step patches with</summary>
    private static async Task InstallAsync(Workspace workspace, string java, string jar, CancellationToken ct)
    {
        Directory.CreateDirectory(workspace.Ovrport);
        // ovrport counts any folder of the version as installed, a half extracted one too
        FileOps.DeleteDirectory(Path.Combine(workspace.Ovrport, "libraries", UniversalStep.Instance));
        var result = await ProcessRunner.RunAsync(new ProcessSpec
        {
            FileName = java,
            Arguments = ["-jar", jar, "install", $"--workspace={workspace.Ovrport}", $"--version={UniversalStep.Instance}"],
            LogPrefix = "[universal-setup] ",
        }, null, ct);
        if (result.ExitCode != 0 || !LibrariesReady(workspace.Ovrport, UniversalStep.Instance))
            throw new BuildException($"ovrport did not install OpenXR loaders {UniversalStep.Instance} " +
                                     $"(exit code {result.ExitCode})", result.TailText);
    }

    /// <summary>Whether ovrport's workspace lists <paramref name="version"/> as installed and has its loaders</summary>
    public static bool LibrariesReady(string ovrportWorkspace, string version)
    {
        var index = Path.Combine(ovrportWorkspace, "installed.json");
        if (!File.Exists(index))
            return false;
        try
        {
            using var installed = JsonDocument.Parse(File.ReadAllText(index));
            if (!installed.RootElement.TryGetProperty("releases", out var releases) ||
                !releases.EnumerateArray().Any(r => r.TryGetProperty("version", out var v) && v.GetString() == version))
                return false;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return false;
        }
        var lib = Path.Combine(ovrportWorkspace, "libraries", version, "lib", "arm64-v8a");
        return Loaders.All(name => new FileInfo(Path.Combine(lib, name)) is { Exists: true, Length: > 0 });
    }
}

/// <summary>Java and ovrport's jar, ready for the universal step</summary>
public sealed record UniversalTools(string Java, string Jar);
