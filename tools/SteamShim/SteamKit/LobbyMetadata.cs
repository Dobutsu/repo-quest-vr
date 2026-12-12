using System;
using System.Collections.Generic;

namespace RepoQuest.Steam
{
    /// <summary>
    /// Lobby data lookups the way Steamworks does them: keys are case-insensitive. R.E.P.O. reads "Region" while a PC
    /// host's lobby stores "region"; an exact lookup returned "" and the joiner picked its own best region, so Photon
    /// said "Game does not exist" (1.5.3-rc2, a player in Asia joining a host in eu)
    /// </summary>
    internal static class LobbyMetadata
    {
        public static string Get(IEnumerable<KeyValuePair<string, string>> metadata, string key)
        {
            if (metadata == null || key == null)
                return "";

            string folded = null;
            foreach (var pair in metadata)
            {
                if (pair.Key == key)
                    return pair.Value ?? "";
                if (folded == null && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    folded = pair.Value ?? "";
            }
            return folded ?? "";
        }
    }
}
