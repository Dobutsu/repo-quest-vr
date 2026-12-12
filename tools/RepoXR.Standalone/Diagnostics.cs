using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BepInEx.Logging;
using ExitGames.Client.Photon;
using Photon.Pun;
using Photon.Realtime;
using Photon.Voice.Unity;
using RepoQuest.Steam;
using RepoXR.UI.Settings;
using UnityEngine;
using UnityEngine.Android;

namespace RepoXR.Standalone
{
    /// <summary>
    /// VR Settings - General: "Diagnostic Log" and "Self-Test" (issue: players who cannot reach Steam have no adb).
    /// The log is every Unity log line (RepoXR, the port, the game), SteamKit's own trace and Photon's, with tokens
    /// masked (<see cref="DiagText.Mask"/>), in the headset's Download/REPO-VR folder, which the Quest's Files app and
    /// a PC over USB both show. While it is on it also records from the next launch, which is where Steam logs in.
    /// The self-test checks the network, Steam, Photon, the mic and the config, shows OK/FAIL in a popup and saves the
    /// same lines next to the log
    /// </summary>
    internal static class Diagnostics
    {
        private const string SharedFolder = "/storage/emulated/0/Download/REPO-VR";
        private const long MaxFileBytes = 10L * 1024 * 1024; // then a new part
        private const long MaxFolderBytes = 40L * 1024 * 1024; // older logs are deleted past this
        private const string FilePrefix = "repo-vr-log-";

        private static readonly object Gate = new();
        private static StreamWriter writer;
        private static long fileBytes;
        private static int part;
        private static string sessionStamp;
        private static string firstPartPath;
        private static string accountName;
        private static string persistentDataPath;
        private static bool steamTraceHooked;
        private static bool flushPending;

        private static readonly Color HeaderColor = new(1f, 0.55f, 0f);

        /// <summary>Where the logs go: Download/REPO-VR, or the app's own folder if shared storage refused</summary>
        public static string Folder { get; private set; }

        public static string CurrentFile { get; private set; }

        public static bool Recording
        {
            get
            {
                lock (Gate)
                    return writer != null;
            }
        }

        private static string FlagPath => Path.Combine(persistentDataPath, "diagnostic-log.on");

        /// <summary>First thing at startup (before Steam): records from here on if the player left the log on</summary>
        public static void Boot()
        {
            persistentDataPath = Application.persistentDataPath;
            DiagProbes.Trace = Write;
            BepInEx.Logging.Logger.Listeners.Add(new VerboseListener());
            Application.logMessageReceivedThreaded += OnUnityLog;
            Application.quitting += () => Stop("the game quit");
            LoadAccountName();

            if (File.Exists(FlagPath))
                Start("left on, recording from launch");
        }

        /// <summary>Once RepoXR's config exists: follows the two settings, and keeps a component for the frame work</summary>
        public static void AttachConfig(GameObject host)
        {
            host.AddComponent<DiagnosticsHost>();

            var config = Plugin.Config;
            if (config.DiagnosticLog.Value != Recording)
                SetRecording(config.DiagnosticLog.Value, false);
            config.DiagnosticLog.SettingChanged += (_, _) => SetRecording(config.DiagnosticLog.Value, true);

            // Not a setting: "Run" starts the test and the option goes back at once
            if (config.RunSelfTest.Value)
                config.RunSelfTest.Value = false;
            config.RunSelfTest.SettingChanged += (_, _) =>
            {
                if (!config.RunSelfTest.Value)
                    return;
                config.RunSelfTest.Value = false;
                DiagnosticsHost.Instance?.RunSelfTest();
            };
        }

        private static void SetRecording(bool on, bool fromMenu)
        {
            try
            {
                if (on)
                {
                    File.WriteAllText(FlagPath, "on");
                    Start(fromMenu ? "turned on in VR Settings" : "on in the config");
                }
                else
                {
                    if (File.Exists(FlagPath))
                        File.Delete(FlagPath);
                    Stop(fromMenu ? "turned off in VR Settings" : "off in the config");
                }
            }
            catch (Exception e)
            {
                Debug.LogError($"[Diag] could not switch the diagnostic log: {e}");
            }

            if (!fromMenu)
                return;
            var text = on
                ? $"Recording to\n{DisplayPath(CurrentFile)}\n\nFor a Steam login problem: quit the game and start it " +
                  "again (it keeps recording), try to connect, then turn this off.\nTokens and passwords are masked."
                : $"Saved in\n{DisplayPath(Folder)}\n\nSee \"how to send us the log\" on the port's page.";
            MenuPopup.Message("DIAGNOSTIC LOG", HeaderColor, text, "OK");
        }

        public static void Start(string reason)
        {
            lock (Gate)
            {
                if (writer != null)
                    return;
                Folder ??= ChooseFolder();
                sessionStamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                part = 1;
                OpenPart();
                firstPartPath = CurrentFile;
            }

            Write($"[Diag] diagnostic log started ({reason})");
            WriteHeader();
            SetSteamTrace(true);
            Debug.Log($"[Diag] diagnostic log: {CurrentFile}");
        }

        public static void Stop(string reason)
        {
            if (!Recording)
                return;
            Write($"[Diag] diagnostic log stopped ({reason})");
            SetSteamTrace(false);
            DiagnosticsHost.Instance?.RestorePhotonLogging();
            lock (Gate)
            {
                writer?.Flush();
                writer?.Dispose();
                writer = null;
            }
        }

        /// <summary>A line for the log (masked); nothing while it is off</summary>
        public static void Write(string line)
        {
            lock (Gate)
            {
                if (writer == null)
                    return;
                var text = $"{DateTime.Now:HH:mm:ss.fff} {DiagText.Mask(line, accountName)}";
                writer.WriteLine(text);
                fileBytes += Encoding.UTF8.GetByteCount(text) + 1;
                flushPending = true;
                if (fileBytes >= MaxFileBytes)
                {
                    writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [Diag] {MaxFileBytes / 1024 / 1024} MB reached, continued in part {part + 1}");
                    writer.Dispose();
                    part++;
                    OpenPart();
                }
            }
        }

        /// <summary>Every second from <see cref="DiagnosticsHost"/>: lines reach the file even if the game crashes</summary>
        public static void Flush()
        {
            lock (Gate)
            {
                if (writer == null || !flushPending)
                    return;
                writer.Flush();
                flushPending = false;
            }
        }

        public static string DisplayPath(string path)
        {
            if (string.IsNullOrEmpty(path))
                return "(nowhere)";
            return path.StartsWith("/storage/emulated/0/") ? path.Substring("/storage/emulated/0/".Length) : path;
        }

        /// <summary>The self-test's lines, next to the logs</summary>
        public static string SaveReport(IEnumerable<string> lines)
        {
            Folder ??= ChooseFolder();
            var path = Path.Combine(Folder, $"repo-vr-selftest-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            var text = new StringBuilder();
            text.AppendLine($"R.E.P.O. VR self-test, {DateTime.Now:yyyy-MM-dd HH:mm:ss zzz}");
            foreach (var line in HeaderLines())
                text.AppendLine(line);
            text.AppendLine();
            foreach (var line in lines)
                text.AppendLine(DiagText.Mask(line, accountName));
            File.WriteAllText(path, text.ToString());
            return path;
        }

        // --- Internals -------------------------------------------------------------------------------------------------

        private static void OpenPart()
        {
            var name = part == 1 ? $"{FilePrefix}{sessionStamp}.txt" : $"{FilePrefix}{sessionStamp}-part{part}.txt";
            CurrentFile = Path.Combine(Folder, name);
            writer = new StreamWriter(new FileStream(CurrentFile, FileMode.Create, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false));
            fileBytes = 0;
            TrimFolder();
        }

        /// <summary>Oldest logs go first; the current session's first part (startup, Steam login) stays</summary>
        private static void TrimFolder()
        {
            try
            {
                var files = new DirectoryInfo(Folder).GetFiles("repo-vr-*.txt").OrderBy(file => file.LastWriteTimeUtc).ToList();
                var total = files.Sum(file => file.Length);
                foreach (var file in files)
                {
                    if (total <= MaxFolderBytes)
                        break;
                    if (file.FullName == CurrentFile || file.FullName == firstPartPath)
                        continue;
                    total -= file.Length;
                    file.Delete();
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Diag] could not trim {Folder}: {e.Message}");
            }
        }

        private static string ChooseFolder()
        {
            foreach (var folder in new[] { SharedFolder, Path.Combine(persistentDataPath, "diagnostics") })
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    var probe = Path.Combine(folder, ".write-test");
                    File.WriteAllText(probe, "ok");
                    File.Delete(probe);
                    return folder;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"[Diag] {folder} is not writable: {e.Message}");
                }
            }
            return persistentDataPath;
        }

        private static void WriteHeader()
        {
            foreach (var line in HeaderLines())
                Write("[Diag] " + line);
        }

        private static IEnumerable<string> HeaderLines()
        {
            yield return $"Port {Application.version} ({Application.identifier}), Unity {Application.unityVersion}, " +
                         $"RepoXR {typeof(Plugin).Assembly.GetName().Version}";
            yield return $"Device {SystemInfo.deviceModel}, {SystemInfo.operatingSystem}, " +
                         $"{SystemInfo.systemMemorySize} MB RAM, GPU {SystemInfo.graphicsDeviceName}";
            yield return $"Network {Application.internetReachability}, language {Application.systemLanguage}, " +
                         $"time zone {TimeZoneInfo.Local.BaseUtcOffset}";
        }

        private static void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            if (!Recording)
                return;
            var level = type switch
            {
                LogType.Error => "E",
                LogType.Assert => "A",
                LogType.Warning => "W",
                LogType.Exception => "X",
                _ => "I",
            };
            var line = $"[{level}] {condition}";
            if (type is LogType.Error or LogType.Exception or LogType.Assert && !string.IsNullOrEmpty(stackTrace))
                line += "\n    " + stackTrace.Trim().Replace("\n", "\n    ");
            Write(line);
            if (type is LogType.Exception or LogType.Error)
                Flush();
        }

        // Shim types in their own methods (see Bootstrap.InstallSteam)
        private static void LoadAccountName()
        {
            try
            {
                accountName = SessionStore.Load(SteamSetup.SessionPath).AccountName;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Diag] no Steam session to read: {e.Message}");
            }
        }

        private static void SetSteamTrace(bool on)
        {
            try
            {
                if (on && !steamTraceHooked)
                {
                    SteamKit2.DebugLog.AddListener((category, message) => Write($"[SteamKit] {category}: {message}"));
                    steamTraceHooked = true;
                }
                // "<session>.debug" turns SteamKit's trace on for good (SteamKitBackend); keep it then
                SteamKit2.DebugLog.Enabled = on || File.Exists(SteamSetup.SessionPath + ".debug");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Diag] SteamKit trace: {e.Message}");
            }
        }

        /// <summary>RepoXR's debug-level lines, which Bootstrap's listener leaves out of logcat</summary>
        private sealed class VerboseListener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs eventArgs)
            {
                if ((eventArgs.Level & LogLevel.Debug) != 0 && eventArgs.Source is not UnityLogSource)
                    Write($"[D] [{eventArgs.Source.SourceName}] {eventArgs.Data}");
            }

            public void Dispose()
            {
            }
        }
    }

    /// <summary>The diagnostics' per-frame work: flushing, Photon's log level, Photon's events, the self-test</summary>
    internal sealed class DiagnosticsHost : MonoBehaviour, IConnectionCallbacks
    {
        private static readonly Color HeaderColor = new(1f, 0.55f, 0f);

        public static DiagnosticsHost Instance { get; private set; }

        private float nextTick;
        private bool photonHooked;
        private bool photonVerbose;
        private PunLogLevel savedPunLevel;
        private DebugLevel savedNetworkLevel;
        private string lastPhotonEvent = "";
        private bool testRunning;

        private void Awake() => Instance = this;

        private void OnApplicationPause(bool paused)
        {
            if (paused)
                Diagnostics.Flush();
        }

        private void Update()
        {
            if (Time.unscaledTime < nextTick)
                return;
            nextTick = Time.unscaledTime + 1f;

            Diagnostics.Flush();

            try
            {
                if (!photonHooked && PhotonNetwork.NetworkingClient != null)
                {
                    PhotonNetwork.AddCallbackTarget(this);
                    photonHooked = true;
                }
                // Applied again and again: connecting copies the server settings' levels over them
                if (Diagnostics.Recording)
                    ApplyPhotonLogging();
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Diag] Photon logging: {e.Message}");
                nextTick = Time.unscaledTime + 30f;
            }
        }

        private void ApplyPhotonLogging()
        {
            if (!photonVerbose)
            {
                savedPunLevel = PhotonNetwork.LogLevel;
                savedNetworkLevel = PhotonNetwork.PhotonServerSettings ? PhotonNetwork.PhotonServerSettings.AppSettings.NetworkLogging : DebugLevel.ERROR;
                photonVerbose = true;
            }
            PhotonNetwork.LogLevel = PunLogLevel.Full;
            if (PhotonNetwork.PhotonServerSettings)
                PhotonNetwork.PhotonServerSettings.AppSettings.NetworkLogging = DebugLevel.INFO;
            if (PhotonNetwork.NetworkingClient?.LoadBalancingPeer != null)
                PhotonNetwork.NetworkingClient.LoadBalancingPeer.DebugOut = DebugLevel.INFO;
        }

        public void RestorePhotonLogging()
        {
            if (!photonVerbose)
                return;
            photonVerbose = false;
            try
            {
                PhotonNetwork.LogLevel = savedPunLevel;
                if (PhotonNetwork.PhotonServerSettings)
                    PhotonNetwork.PhotonServerSettings.AppSettings.NetworkLogging = savedNetworkLevel;
                if (PhotonNetwork.NetworkingClient?.LoadBalancingPeer != null)
                    PhotonNetwork.NetworkingClient.LoadBalancingPeer.DebugOut = savedNetworkLevel;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[Diag] Photon logging: {e.Message}");
            }
        }

        // --- Photon's connection events, for the log and the self-test ----------------------------------------------

        private void PhotonEvent(string text)
        {
            lastPhotonEvent = $"{DateTime.Now:HH:mm:ss} {text}";
            Debug.Log("[Diag][Photon] " + text);
        }

        public void OnConnected() => PhotonEvent("connected to the name server");
        public void OnConnectedToMaster() => PhotonEvent($"on the master server, region {PhotonNetwork.CloudRegion}");
        public void OnDisconnected(DisconnectCause cause) => PhotonEvent($"disconnected: {cause}");
        public void OnRegionListReceived(RegionHandler regionHandler) => PhotonEvent("region list received");
        public void OnCustomAuthenticationResponse(Dictionary<string, object> data) => PhotonEvent("Steam authentication accepted");
        public void OnCustomAuthenticationFailed(string debugMessage) => PhotonEvent($"Steam authentication failed: {debugMessage}");

        // --- Self-test ----------------------------------------------------------------------------------------------

        public void RunSelfTest()
        {
            if (testRunning)
                return;
            StartCoroutine(SelfTest());
        }

        private IEnumerator SelfTest()
        {
            testRunning = true;
            // A frame later: "Run" was picked inside the option's own event
            yield return null;
            ResetRunOption();

            var lines = new List<string>();
            var popup = MenuPopup.Message("SELF-TEST", HeaderColor, "Running, about 20 seconds.\nSay something into the mic now.", "Close");
            void Add(string status, string name, string detail)
            {
                var line = DiagText.Line(status, name, detail);
                lines.Add(line);
                Diagnostics.Write("[Diag][SelfTest] " + line);
                Debug.Log("[Diag][SelfTest] " + line);
                popup.SetText(string.Join("\n", lines.Select(Short)) + "\n\nRunning...");
            }

            Diagnostics.Write("[Diag][SelfTest] started");
            var mic = StartCoroutine(MicTest(Add));

            // Network
            var reach = Application.internetReachability;
            Add(reach == NetworkReachability.NotReachable ? "FAIL" : "OK", "Network", reach == NetworkReachability.NotReachable ? "no network (Wi-Fi off?)" : "Wi-Fi/network up");
            var dns = Task.Run(() => DiagProbes.Dns("api.steampowered.com"));
            yield return Wait(dns);
            Add(dns.Result.ok ? "OK" : "FAIL", "DNS", dns.Result.detail);

            // Steam
            var cm = Task.Run(DiagProbes.SteamCm);
            yield return Wait(cm);
            Add(cm.Result.ok ? "OK" : "FAIL", "Steam servers", cm.Result.detail);
            yield return SteamTest(Add);

            // Photon
            var ns = Task.Run(() => DiagProbes.Tcp(DiagProbes.PhotonNameServer, 443));
            yield return Wait(ns);
            PhotonTest(Add, ns.Result);

            yield return mic;

            ConfigTest(Add);
            Add(Diagnostics.Recording ? "OK" : "INFO", "Diagnostic log",
                Diagnostics.Recording ? "recording to " + Diagnostics.DisplayPath(Diagnostics.CurrentFile) : "off");

            string saved;
            try
            {
                saved = "Saved: " + Diagnostics.DisplayPath(Diagnostics.SaveReport(lines));
            }
            catch (Exception e)
            {
                saved = "Could not save the report: " + e.Message;
            }
            Diagnostics.Write("[Diag][SelfTest] " + saved);
            popup.SetText(string.Join("\n", lines.Select(Short)) + "\n\n" + saved);
            testRunning = false;
        }

        private static string Short(string line) => line.Length > 70 ? line.Substring(0, 69) + "..." : line;

        private static IEnumerator Wait(Task task)
        {
            while (!task.IsCompleted)
                yield return null;
        }

        /// <summary>The "Run" option back to "Idle", so it can be picked again</summary>
        private static void ResetRunOption()
        {
            foreach (var option in FindObjectsOfType<SettingOption>())
                if (option.settingName == nameof(Config.RunSelfTest) && option.GetComponent<MenuTwoOptions>() is { } choice)
                    choice.OnOption2();
        }

        private IEnumerator SteamTest(Action<string, string, string> add)
        {
            SessionStore session = null;
            try
            {
                session = SessionStore.Load(SteamSetup.SessionPath);
            }
            catch (Exception e)
            {
                add("FAIL", "Steam login saved", "cannot read it: " + e.Message);
            }
            if (session != null)
                add(session.HasLogin ? "OK" : "FAIL", "Steam login saved",
                    session.HasLogin ? $"account {DiagText.ShortAccount(session.AccountName)}" : "none: log in with the Steam button in the main menu");

            var backend = SteamSetup.Backend;
            if (backend == null)
            {
                add("FAIL", "Steam logon", "offline (no saved login, or logged out)");
                yield break;
            }

            var until = Time.unscaledTime + 15f;
            while (!backend.IsLoggedOn && !backend.LoginRejected && Time.unscaledTime < until)
                yield return null;

            if (backend.IsLoggedOn)
                add("OK", "Steam logon", "logged on" + (backend.PersonaKnown ? "" : ", name not received yet"));
            else if (backend.LoginRejected)
                add("FAIL", "Steam logon", $"login rejected ({backend.LastLogonFailure}): log in again");
            else
                add("FAIL", "Steam logon", "not logged on after 15 s; " +
                    (backend.IsConnected ? "connected, no answer" : "no connection") +
                    (backend.LastLogonFailure.Length > 0 ? $", last failure {backend.LastLogonFailure}" : "") +
                    (backend.LastDisconnect.Length > 0 ? $", {backend.LastDisconnect}" : ""));
        }

        private void PhotonTest(Action<string, string, string> add, (bool ok, string detail) nameServer)
        {
            try
            {
                var state = PhotonNetwork.NetworkClientState;
                var last = lastPhotonEvent.Length > 0 ? $", last: {lastPhotonEvent}" : "";
                if (PhotonNetwork.IsConnectedAndReady)
                    add("OK", "Photon", $"connected, region {PhotonNetwork.CloudRegion}, ping {PhotonNetwork.GetPing()} ms");
                else if (nameServer.ok)
                    add("INFO", "Photon", $"server reachable ({nameServer.detail}); not connected now ({state}, " +
                        $"connects when you join or host){last}");
                else
                    add("FAIL", "Photon", $"server not reachable: {nameServer.detail}{last}");

                var cause = PhotonNetwork.NetworkingClient?.DisconnectedCause ?? DisconnectCause.None;
                if (cause != DisconnectCause.None && cause != DisconnectCause.DisconnectByClientLogic)
                    add("WARN", "Photon last drop", cause.ToString());
            }
            catch (Exception e)
            {
                add("FAIL", "Photon", e.Message);
            }
        }

        private static IEnumerator MicTest(Action<string, string, string> add)
        {
            var permitted = Permission.HasUserAuthorizedPermission(Permission.Microphone);
            var devices = Microphone.devices;
            add(permitted ? "OK" : "FAIL", "Mic permission", permitted
                ? $"granted, {devices.Length} device(s)"
                : "denied: Quest Settings - Apps - R.E.P.O. - Permissions - Microphone");
            if (!permitted || devices.Length == 0)
                yield break;

            // Voice chat holds the mic in a game: read its level meter. Otherwise record 3 s ourselves
            var recorder = FindObjectsOfType<Recorder>().FirstOrDefault(r => r && r.RecordingEnabled);
            var peak = 0f;
            if (recorder != null)
            {
                var until = Time.unscaledTime + 3f;
                while (Time.unscaledTime < until)
                {
                    peak = Mathf.Max(peak, recorder.LevelMeter?.CurrentPeakAmp ?? 0f);
                    yield return null;
                }
                add(peak > 0.01f ? "OK" : "WARN", "Mic signal", $"voice chat level {peak:0.000}" +
                    (recorder.TransmitEnabled ? "" : ", not transmitting (push to talk?)") + (peak > 0.01f ? "" : ": silent, muted?"));
                yield break;
            }

            if (Microphone.IsRecording(null))
            {
                add("INFO", "Mic signal", "the mic is in use, not measured");
                yield break;
            }

            AudioClip clip = null;
            try
            {
                clip = Microphone.Start(null, false, 3, 16000);
            }
            catch (Exception e)
            {
                add("FAIL", "Mic signal", "cannot open the mic: " + e.Message);
            }
            if (clip == null)
                yield break;

            yield return new WaitForSecondsRealtime(3.2f);
            try
            {
                var samples = new float[clip.samples * clip.channels];
                clip.GetData(samples, 0);
                peak = samples.Length == 0 ? 0f : samples.Max(Mathf.Abs);
                add(peak > 0.01f ? "OK" : "WARN", "Mic signal", $"peak {peak:0.000}" + (peak > 0.01f ? "" : ": silent, muted or nothing said?"));
            }
            finally
            {
                Microphone.End(null);
                Destroy(clip);
            }
        }

        private static void ConfigTest(Action<string, string, string> add)
        {
            try
            {
                var file = Plugin.Config.File;
                var path = file.ConfigFilePath;
                var text = File.ReadAllText(path);
                file.Save();
                var probe = path + ".write-test";
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                add("OK", "RepoXR config", $"read {text.Length} bytes, saved ({Path.GetFileName(path)})");
            }
            catch (Exception e)
            {
                add("FAIL", "RepoXR config", e.Message);
            }
        }
    }
}
