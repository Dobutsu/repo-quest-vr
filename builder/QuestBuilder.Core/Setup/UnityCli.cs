using System.Text.Json;

namespace RepoQuest.Builder.Setup;

/// <summary>
/// Unity's command line (the "unity" binary, pinned in kit.json): installs the editor with its Android modules, signs
/// the player in to their Unity account in the browser and activates the free Personal license. It shares Unity Hub's
/// settings, editor list and sign-in, so an editor or a sign-in from the Hub counts too. It replaced the Hub's own
/// "--headless" mode, which Unity Hub 4.0 (2026-11) removed.
/// </summary>
public static class UnityCli
{
    /// <summary>The CLI's exit code for "not signed in, the session expired, or permission was denied"</summary>
    public const int AuthError = 3;

    public static ProcessSpec Spec(string cli, IEnumerable<string> arguments, bool interactive = false) => new()
    {
        FileName = cli,
        Arguments = [.. interactive ? [] : new[] { "--non-interactive" }, "--no-color", .. arguments],
        Environment = new Dictionary<string, string?>
        {
            // No usage analytics or crash reports from the player's machine, no banner or pager in the log
            ["DO_NOT_TRACK"] = "1",
            ["UNITY_NO_CLI_INVOKED_TELEMETRY"] = "1",
            ["UNITY_NO_CRASH_REPORT"] = "1",
            ["UNITY_NO_BANNER"] = "1",
            ["UNITY_NO_PAGER"] = "1",
        },
        LogPrefix = "[unity-cli] ",
    };

    public static Task<ProcessResult> RunAsync(string cli, IEnumerable<string> arguments, Action<string>? onLine = null,
        CancellationToken ct = default) =>
        ProcessRunner.RunAsync(Spec(cli, arguments), onLine, ct);

    /// <summary>
    /// Opens Unity's sign-in page in the browser and waits until the player has signed in (or <paramref name="ct"/>
    /// stops it); then activates the Personal license. True when Unity has a license afterwards.
    /// </summary>
    public static async Task<bool> SignInAsync(string cli, CancellationToken ct)
    {
        var login = await ProcessRunner.RunAsync(Spec(cli, ["auth", "login"], interactive: true), ct: ct);
        if (login.ExitCode != 0)
        {
            Log.Warn($"Unity sign-in did not finish (exit code {login.ExitCode})");
            return false;
        }
        return await ActivatePersonalAsync(cli, ct);
    }

    /// <summary>
    /// The free Unity Personal license for the signed-in account (the player accepted its terms in the license
    /// dialog). False when nobody is signed in or the activation failed.
    /// </summary>
    public static async Task<bool> ActivatePersonalAsync(string cli, CancellationToken ct)
    {
        var result = await RunAsync(cli, ["license", "activate", "--personal", "--accept-eula"], ct: ct);
        if (result.ExitCode == AuthError)
        {
            Log.Info("Unity license: not signed in to a Unity account");
            return false;
        }
        if (result.ExitCode != 0)
        {
            Log.Warn($"Unity license: activation failed (exit code {result.ExitCode})");
            return false;
        }
        return UnityLicense.LooksLicensed() || await IsLicensedAsync(cli, ct);
    }

    /// <summary>"license status": an active license (the CLI asks Unity's licensing client)</summary>
    public static async Task<bool> IsLicensedAsync(string cli, CancellationToken ct) =>
        await DataAsync(cli, ["license", "status"], ct) is { } data &&
        data.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True;

    /// <summary>The editor install path the CLI and Unity Hub share</summary>
    public static async Task<string?> InstallPathAsync(string cli, CancellationToken ct) =>
        await DataAsync(cli, ["install-path", "--get"], ct) is { } data && data.TryGetProperty("path", out var path)
            ? path.GetString()
            : null;

    /// <summary>The "data" of a command's --json answer; null when it failed or printed something else</summary>
    private static async Task<JsonElement?> DataAsync(string cli, string[] arguments, CancellationToken ct)
    {
        var result = await RunAsync(cli, ["--json", .. arguments], ct: ct);
        var text = string.Join('\n', result.Tail);
        var start = text.IndexOf('{');
        if (result.ExitCode != 0 || start < 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(text[start..]);
            return doc.RootElement.TryGetProperty("data", out var data) ? data.Clone() : null;
        }
        catch (JsonException e)
        {
            Log.Debug($"unity {string.Join(' ', arguments)}: {e.Message}");
            return null;
        }
    }
}
