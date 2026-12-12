using System.Diagnostics;
using Xunit;

namespace CsMesh.Tests;

public sealed class ExternalToolTests
{
    /// <summary>
    /// A tool that never exits must cost its limit, not the suite. ping and sleep stand in for it:
    /// each is present on its platform and keeps its output open for the whole thirty seconds.
    /// </summary>
    [Fact]
    public void A_tool_that_does_not_exit_is_killed_at_the_limit()
    {
        var (tool, arguments) = OperatingSystem.IsWindows() ? ("ping", "-n 30 127.0.0.1") : ("sleep", "30");

        var clock = Stopwatch.StartNew();
        var ran = ExternalTool.TryRun(tool, arguments, out var output, TimeSpan.FromSeconds(1));

        Assert.False(ran);
        Assert.Contains("did not exit within 1s", output, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed}");
    }

    [Fact]
    public void A_tool_that_exits_returns_its_output()
    {
        Assert.True(ExternalTool.TryRun("dotnet", "--version", out var output), output);
        Assert.Matches(@"^\d+\.\d+", output);
    }
}
