using System.Text.Json.Nodes;
using static Envoy.ControlPlane.Tools.BindingIntegrity;

namespace Envoy.ControlPlane.Tools;

internal static class EnvoyReplayFixture
{
    private const string Oracle = "tests/resources/GoOracle";
    private const string Fixture = "tests/resources/envoy/split-delta-replay.json";

    internal static async Task RunAsync(bool generate)
    {
        var sources = JsonNode.Parse(File.ReadAllText("schemas/validation/sources.lock.json"))!;
        string goVersion = sources["corpus"]!["goVersion"]!.GetValue<string>();
        var goEnvironment = new Dictionary<string, string> { ["GOTOOLCHAIN"] = "local" };
        string version = await BuildProcess.RunAsync("go", ["version"], Oracle, goEnvironment);
        Require(version.StartsWith("go version go" + goVersion + " ", StringComparison.Ordinal),
            "Envoy replay fixture requires Go " + goVersion + ". Detected: " + version.Trim());
        string revision = await ResourceVerification.VerifyGoModulesAsync(goEnvironment);

        string candidate = Path.GetTempFileName();
        try
        {
            await BuildProcess.RunAsync("go", ["run", "-mod=readonly", ".", "envoy-replay", revision, candidate], Oracle, goEnvironment);
            byte[] actual = await File.ReadAllBytesAsync(candidate);
            if (generate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Fixture)!);
                await File.WriteAllBytesAsync(Fixture, actual);
                Console.WriteLine("Generated " + Fixture);
                return;
            }

            const string regenerate = " Run envoy replay-fixture generate and review the diff.";
            Require(File.Exists(Fixture), Fixture + " is missing." + regenerate);
            byte[] expected = await File.ReadAllBytesAsync(Fixture);
            Require(actual.AsSpan().SequenceEqual(expected), Fixture + " differs from the pinned Go output." + regenerate);
            Console.WriteLine("Verified three upstream split-Delta snapshots in " + Fixture);
        }
        finally
        {
            File.Delete(candidate);
        }
    }
}
