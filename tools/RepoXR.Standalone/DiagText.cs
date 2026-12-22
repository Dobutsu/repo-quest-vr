using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace RepoXR.Standalone
{
    /// <summary>
    /// The diagnostic log's text rules, without Unity: what gets masked before a line reaches the file, and reading
    /// Steam's server list. Plain .NET so they can be tested on the Mac
    /// </summary>
    public static class DiagText
    {
        private const string Masked = "[masked]";

        // Steam's refresh/access tokens are JWTs
        private static readonly Regex Jwt =
            new(@"eyJ[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}\.[A-Za-z0-9_\-]{4,}");

        // key=value / "key": "value" / key: value for anything that can log a player in
        private static readonly Regex Secret = new(
            @"(?i)\b(refresh_?token|access_?token|token|password|passwd|guard_?data|steam_?guard|auth_?code|two_?factor_?code|" +
            @"ticket|auth_?ticket|authvalues?|auth_?session_?ticket|session_?key|secret|cookie|machine_?id)(""?\s*[:=]\s*""?)([^\s"",;&}\]]+)",
            RegexOptions.None);

        // Session tickets and keys logged as hex or base64
        private static readonly Regex LongHex = new(@"\b[0-9A-Fa-f]{40,}\b");
        private static readonly Regex LongBase64 = new(@"[A-Za-z0-9+/]{64,}={0,2}");

        /// <summary>The line with tokens, passwords and tickets replaced; <paramref name="accountName"/> (the Steam
        /// login name, if known) shortened to its first two letters</summary>
        public static string Mask(string line, string accountName = null)
        {
            if (string.IsNullOrEmpty(line))
                return line;

            line = Jwt.Replace(line, "eyJ" + Masked);
            line = Secret.Replace(line, m => m.Groups[1].Value + m.Groups[2].Value + Masked);
            line = LongHex.Replace(line, "[hex " + Masked + "]");
            line = LongBase64.Replace(line, "[base64 " + Masked + "]");
            if (!string.IsNullOrEmpty(accountName) && accountName.Length >= 3)
                line = Regex.Replace(line, Regex.Escape(accountName), ShortAccount(accountName), RegexOptions.IgnoreCase);
            return line;
        }

        /// <summary>"dm***" for "dmitry": enough to tell accounts apart in a log, not enough to log in</summary>
        public static string ShortAccount(string accountName) =>
            string.IsNullOrEmpty(accountName) ? "" : accountName.Substring(0, Math.Min(2, accountName.Length)) + "***";

        /// <summary>
        /// Steam's WebSocket servers as host:port (what SteamKit connects to: TCP logons stopped working on
        /// 21.12.2026), in the order Steam gave: GetCMListForConnect's "websockets" entries (objects), or GetCMList's
        /// "serverlist_websockets" (strings). TCP entries ("netfilter", "serverlist") are skipped
        /// </summary>
        public static List<(string host, int port)> ParseCmList(string json)
        {
            var result = new List<(string, int)>();
            if (string.IsNullOrEmpty(json))
                return result;

            // GetCMList: "serverlist_websockets":["cmp1-sgp1.steamserver.net:27019",...]
            var legacy = Regex.Match(json, @"""serverlist_websockets""\s*:\s*\[([^\]{]*)\]");
            if (legacy.Success)
                foreach (Match entry in Regex.Matches(legacy.Groups[1].Value, @"""([^""]+)"""))
                    AddEndpoint(result, entry.Groups[1].Value);

            // GetCMListForConnect: {"endpoint":"cmp1-sgp1.steamserver.net:443","type":"websockets",...}
            foreach (Match server in Regex.Matches(json, @"\{[^{}]*\}"))
            {
                var type = Regex.Match(server.Value, @"""type""\s*:\s*""([^""]+)""");
                var endpoint = Regex.Match(server.Value, @"""endpoint""\s*:\s*""([^""]+)""");
                if (type.Success && endpoint.Success && type.Groups[1].Value == "websockets")
                    AddEndpoint(result, endpoint.Groups[1].Value);
            }
            return result;
        }

        private static void AddEndpoint(List<(string, int)> result, string value)
        {
            var colon = value.LastIndexOf(':');
            if (colon > 0 && int.TryParse(value.Substring(colon + 1), out var port))
                result.Add((value.Substring(0, colon), port));
        }

        /// <summary>One self-test line: "OK   Steam login: ..."</summary>
        public static string Line(string status, string name, string detail) =>
            $"{status,-4} {name}: {detail}";
    }
}
