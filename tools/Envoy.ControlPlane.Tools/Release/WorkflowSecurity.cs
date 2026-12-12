using System.Text.Json;
using System.Text.RegularExpressions;
using static Envoy.ControlPlane.Tools.BindingIntegrity;

namespace Envoy.ControlPlane.Tools;

internal static partial class WorkflowSecurity
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not ["verify", "--cache", var cache])
        {
            Console.Error.WriteLine("Usage: workflows verify --cache <external-tool-cache>");
            return 1;
        }
        string actionlint = await PinnedReleaseTool.GetAsync("actionlint", cache);
        await BuildProcess.RunAsync(actionlint, ["-shellcheck="]);
        string zizmor = await PinnedReleaseTool.GetAsync("zizmor", cache);
        await BuildProcess.RunAsync(zizmor, ["--offline", "--min-severity", "low", ".github/workflows"]);
        string actionsLock = await PinnedReleaseTool.GetAsync("gh-actions-lock", cache);
        string result = await BuildProcess.RunAsync(actionsLock, ["--verify", "--json=valid,dependencies,findings"]);
        VerifyActionRefs(result);
        return 0;
    }

    internal static void VerifyActionRefs(string result)
    {
        // The lock's symbolic provenance can name a branch even when the workflow invokes a bare commit.
        using var document = JsonDocument.Parse(result);
        var dependencies = document.RootElement.GetProperty("dependencies");
        Require(document.RootElement.GetProperty("valid").GetBoolean() && dependencies.GetArrayLength() > 0,
            "Expected a verified Actions dependency inventory");
        foreach (var action in dependencies.EnumerateArray())
        {
            string name = action.GetProperty("nwo").GetString()!;
            string reference = action.GetProperty("ref").GetString()!;
            string commit = action.GetProperty("sha").GetString()!;
            bool pinned = Commit().IsMatch(commit) && reference == commit;
            if (name.Equals("dorny/test-reporter", StringComparison.OrdinalIgnoreCase))
            {
                Require(pinned, "The test reporter must use its locked full commit SHA");
            }
            else
            {
                Require(pinned || ReleaseTag().IsMatch(reference), $"Expected a full version tag or locked SHA for {name}@{reference}");
            }
        }
    }

    [GeneratedRegex(@"\A[0-9a-f]{40}\z")]
    private static partial Regex Commit();

    [GeneratedRegex(@"\Av[0-9]+\.[0-9]+\.[0-9]+\z")]
    private static partial Regex ReleaseTag();
}
