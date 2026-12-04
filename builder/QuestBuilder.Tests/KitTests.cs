using System.Text.Json.Nodes;

namespace RepoQuest.Builder.Tests;

/// <summary>Which kit changes a code-only update (scripts-only Unity build) may bring</summary>
public sealed class KitTests : IDisposable
{
    private readonly string kitDir = Directory.CreateTempSubdirectory("repoquest-kit").FullName;

    public KitTests()
    {
        File.Copy(Path.Combine(CoreTests.RepoRoot(), "builder", "kit.json"), Path.Combine(kitDir, "kit.json"));
        Write("prebuilt/repoxr/RepoXR.dll", "repoxr");
        Write("prebuilt/standalone/RepoXR.Standalone.dll", "standalone");
        Write("prebuilt/steam/SteamKit2.dll", "steamkit");
        Write("prebuilt/repoxr-android/repoxrassets", "bundle");
        Write("scripts/generate_shaders.py", "shaders");
        Write("unity-tools/Editor/QuestBuild.cs", "editor");
        Write("unity-tools/Runtime/PerfLog.cs", "perf");
        Write("unity-tools/Runtime/StereoHalo.cs", "halo");
        Write("unity-tools/Runtime/StereoHalo.cs.meta", "guid");
        Write("unity-tools/Runtime/Shaders/Halo.shader", "shader");
        Write("licenses/LICENSE.txt", "license");
    }

    public void Dispose() => Directory.Delete(kitDir, recursive: true);

    private void Write(string rel, string text)
    {
        var path = Path.Combine(kitDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private (string Code, string Assets) Hashes()
    {
        var kit = Kit.Load(kitDir);
        return (kit.CodeHash, kit.AssetsHash);
    }

    [Theory]
    [InlineData("prebuilt/repoxr/RepoXR.dll")]
    [InlineData("prebuilt/standalone/RepoXR.Standalone.dll")]
    [InlineData("prebuilt/steam/SteamKit2.dll")]
    [InlineData("unity-tools/Runtime/PerfLog.cs")]
    [InlineData("unity-tools/Runtime/NewScript.cs")]
    public void CodeChange_KeepsTheAssets(string rel)
    {
        var before = Hashes();
        Write(rel, "changed");
        var after = Hashes();
        Assert.NotEqual(before.Code, after.Code);
        Assert.Equal(before.Assets, after.Assets);
    }

    [Theory]
    [InlineData("prebuilt/repoxr-android/repoxrassets")]
    [InlineData("scripts/generate_shaders.py")]
    [InlineData("unity-tools/Editor/QuestBuild.cs")]
    // Prefabs use it by its fixed GUID: its fields must match the assets
    [InlineData("unity-tools/Runtime/StereoHalo.cs")]
    [InlineData("unity-tools/Runtime/Shaders/Halo.shader")]
    public void AssetChange_IsNotCode(string rel)
    {
        var before = Hashes();
        Write(rel, "changed");
        Assert.NotEqual(before.Assets, Hashes().Assets);
    }

    [Fact]
    public void NewVersionAndTestedGames_ChangeNeither()
    {
        var before = Hashes();
        var path = Path.Combine(kitDir, "kit.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["version"] = "9.9.9";
        json["testedGames"]!.AsArray().Add(new JsonObject { ["name"] = "v9", ["assemblyCSharp"] = "00" });
        File.WriteAllText(path, json.ToJsonString());
        Write("licenses/LICENSE.txt", "another license");
        // A newer Unity CLI installs Unity, it builds nothing
        json["downloads"]!["unityCli"]!["version"] = "9.9.9";
        File.WriteAllText(path, json.ToJsonString());
        Assert.Equal(before, Hashes());
    }

    [Fact]
    public void NewPinnedDownload_ChangesTheAssets()
    {
        var before = Hashes();
        var path = Path.Combine(kitDir, "kit.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!;
        json["unity"]!["version"] = "6000.3.99f1";
        File.WriteAllText(path, json.ToJsonString());
        Assert.NotEqual(before.Assets, Hashes().Assets);
    }
}
