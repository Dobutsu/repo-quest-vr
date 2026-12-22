using System.Collections.Generic;
// Diagnostics text rules and network probes (tools/RepoXR.Standalone/Diag*.cs) on the Mac: dotnet run --project tools/DiagTests
// The "live" checks need the internet (Steam directory, Steam TCP servers, Photon name server).
using System;
using RepoXR.Standalone;
int fails = 0;
void Check(string name, bool ok, string got) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}: {got}"); if (!ok) fails++; }
string jwt = "eyJhbGciOiJFZERTQSJ9.eyJpc3MiOiJyOnN0ZWFtIiwic3ViIjoiNzY1NjExOTgwMDAwMDAwMDAifQ.c2lnbmF0dXJlX2J5dGVzX2hlcmVfYWJj";
var cases = new (string input, string mustNot)[] {
  ($"[SteamKit] logon with {jwt} ok", jwt),
  ("RefreshToken=abc123secretvalue; next", "abc123secretvalue"),
  ("{\"access_token\": \"zzz999yyy\", \"x\":1}", "zzz999yyy"),
  ("password: hunter2hunter", "hunter2hunter"),
  ("GuardData=ABCDEF0123456789", "ABCDEF0123456789"),
  ("ticket 14000000a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f6071829 sent", "14000000a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f6071829"),
  ("AuthValues: UserId=765, AuthGetParameters=ticket=DEADBEEF", "DEADBEEF"),
  ("logging in as dmitrykiselev87 now", "dmitrykiselev87"),
};
foreach (var (input, secret) in cases) { var m = DiagText.Mask(input, "dmitrykiselev87"); Check("mask", !m.Contains(secret), m); }
var keep = "[Steam] logged on as 76561198000000000, region eu, ping 40 ms, Photon OnConnectedToMaster";
Check("keeps normal lines", DiagText.Mask(keep) == keep, DiagText.Mask(keep));
Check("short account", DiagText.ShortAccount("dmitry") == "dm***", DiagText.ShortAccount("dmitry"));
var json = "{\"response\":{\"serverlist\":[{\"endpoint\":\"cmp1-fra1.steamserver.net:27017\",\"legacy_endpoint\":\"1.2.3.4:27017\",\"type\":\"netfilter\",\"dc\":\"fra1\",\"realm\":\"steamglobal\",\"load\":10,\"wtd_load\":1.5},{\"endpoint\":\"ext1-fra1.steamserver.net:443\",\"type\":\"websockets\"}],\"success\":true}}";
var list = DiagText.ParseCmList(json);
// SteamKit connects over WebSocket (TCP logons fail since 21.12.2026): only "websockets" servers count
Check("cm parse", list.Count == 1 && list[0].host == "ext1-fra1.steamserver.net" && list[0].port == 443, string.Join(",", list));
var legacyJson = "{\"response\":{\"serverlist\":[\"155.133.230.50:27017\",\"103.10.124.125:27018\"],\"serverlist_websockets\":[\"ext1-sgp1.steamserver.net:443\",\"cmp2-sgp1.steamserver.net:27019\"],\"result\":1}}";
var l2 = DiagText.ParseCmList(legacyJson);
Check("cm parse legacy", l2.Count == 2 && l2[0].host == "ext1-sgp1.steamserver.net" && l2[1].port == 27019, string.Join(",", l2));
Check("cm parse netfilter-only gives none", DiagText.ParseCmList("{\"serverlist\":[{\"endpoint\":\"a:1\",\"type\":\"netfilter\"}]}").Count == 0, "");
// Lobby data: case-insensitive like Steamworks (the game reads "Region", a PC host writes "region")
var lobbyData = new Dictionary<string, string> { ["BuildName"] = "v0.5.4.net3", ["region"] = "eu", ["RoomName"] = "1097" };
Check("lobby key exact", RepoQuest.Steam.LobbyMetadata.Get(lobbyData, "region") == "eu", RepoQuest.Steam.LobbyMetadata.Get(lobbyData, "region"));
Check("lobby key other case", RepoQuest.Steam.LobbyMetadata.Get(lobbyData, "Region") == "eu", RepoQuest.Steam.LobbyMetadata.Get(lobbyData, "Region"));
Check("lobby key missing", RepoQuest.Steam.LobbyMetadata.Get(lobbyData, "HasPassword") == "", "");
var both = new Dictionary<string, string> { ["region"] = "eu", ["Region"] = "asia" };
Check("lobby exact case wins", RepoQuest.Steam.LobbyMetadata.Get(both, "Region") == "asia", RepoQuest.Steam.LobbyMetadata.Get(both, "Region"));
// Live network
DiagProbes.Trace = s => Console.WriteLine("  trace " + s);
var dns = await DiagProbes.Dns("api.steampowered.com"); Check("live dns", dns.ok, dns.detail);
var bad = await DiagProbes.Dns("no-such-host.invalid"); Check("live dns failure reported", !bad.ok, bad.detail);
var cm = await DiagProbes.SteamCm(); Check("live steam cm", cm.ok, cm.detail);
var ns = await DiagProbes.Tcp(DiagProbes.PhotonNameServer, 443); Check("live photon ns", ns.ok, ns.detail);
var closed = await DiagProbes.Tcp("127.0.0.1", 9, 2000); Check("closed port reported", !closed.ok, closed.detail);
Console.WriteLine(DiagText.Line("OK", "Steam logon", "logged on"));
Console.WriteLine(fails == 0 ? "ALL PASS" : $"{fails} FAILED");
return fails;
