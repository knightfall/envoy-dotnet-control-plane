namespace Envoy.ControlPlane.Tools;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args is ["--help"])
        {
            Console.WriteLine("Commands: workflows verify --cache <tool-cache>, release prepare --output <new-directory> --cache <tool-cache>, upstream <sync|inspect|export|report|diff>, bindings <generate|verify>, validation verify, repository verify, transport <verify|benchmark>, envoy <verify|replay-fixture>, patch <output-directory> [binding-lock]");
            return 0;
        }

        switch (args[0])
        {
            case "release":
                return await ReleaseCandidate.RunAsync(args[1..]);
            case "workflows":
                return await WorkflowSecurity.RunAsync(args[1..]);
            case "upstream":
                return await Upstream.RunAsync(args[1..]);
            case "bindings":
                return await Bindings.RunAsync(args[1..]);
            case "validation":
                return await Validation.RunAsync(args[1..]);
            case "repository":
                return await RepositoryVerification.RunAsync(args[1..]);
            case "transport":
                return await TransportVerification.RunAsync(args[1..]);
            case "envoy":
                return await EnvoyVerification.RunAsync(args[1..]);
            case "patch":
                return PatchBindings.Run(args[1..]);
            default:
                Console.Error.WriteLine("Unknown command: " + args[0]);
                return 1;
        }
    }
}
