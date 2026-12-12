using System.Text.Json;
using Envoy.ControlPlane.Tools;
using Xunit;

namespace Envoy.ControlPlane.Upstream.Tests;

public sealed class WorkflowSecurityTests
{
    private const string Commit = "79b4b4400dc2354b89e9dd811ef9caa9bdd4f665";

    [Theory]
    [InlineData("dorny/test-reporter", "main")]
    [InlineData("Dorny/test-reporter", "v1.2.3")]
    [InlineData("dorny/test-reporter", "79b4b44")]
    [InlineData("dorny/test-reporter", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("actions/checkout", "main")]
    [InlineData("actions/checkout", "v7")]
    [InlineData("actions/checkout", "refs/heads/release")]
    public void MovingOrMismatchedActionRefs_AreRejectedEvenWithAValidLock(string name, string reference)
    {
        Assert.Throws<InvalidOperationException>(() => WorkflowSecurity.VerifyActionRefs(Inventory(name, reference)));
    }

    [Fact]
    public void LockedReporterAndFullVersionTags_AreAccepted()
    {
        WorkflowSecurity.VerifyActionRefs(Inventory("dorny/test-reporter", Commit));
        WorkflowSecurity.VerifyActionRefs(Inventory("actions/checkout", "v7.0.1"));
    }

    private static string Inventory(string name, string reference) => JsonSerializer.Serialize(new
    {
        valid = true,
        dependencies = new[] { new { nwo = name, @ref = reference, sha = Commit } },
    });
}
