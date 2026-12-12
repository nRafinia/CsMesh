using System.Diagnostics;

namespace CsMesh.Tests;

/// <summary>
/// Starts an optional external tool and waits for it. Used only by attributes that decide at
/// discovery time whether a tool exists, so a missing tool is a skipped test rather than a failure.
///
/// On Windows the tool is launched through <c>cmd.exe</c>: npm installs <c>mmdc</c> as a <c>.cmd</c>
/// shim, and a direct <see cref="Process.Start(ProcessStartInfo)"/> resolves only <c>.exe</c>, so the
/// mermaid validation silently skipped on every Windows machine even with mermaid-cli installed.
///
/// The limit covers the whole run. Reading the streams to their end first made it unreachable: a
/// tool that never exits never closes them, and mermaid-cli does exactly that when its headless
/// browser does not shut down, which held the suite for twenty minutes. At the limit the process
/// tree is killed -- the shell alone would leave the tool running behind it.
/// </summary>
internal static class ExternalTool
{
    internal static bool TryRun(string fileName, string arguments, out string output, TimeSpan? limit = null)
    {
        output = "";
        try
        {
            var info = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe", $"/c {fileName} {arguments}")
                : new ProcessStartInfo(fileName, arguments);
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            info.UseShellExecute = false;
            info.CreateNoWindow = true;

            using var process = Process.Start(info);
            if (process == null) return false;

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var allowed = limit ?? TimeSpan.FromSeconds(60);

            if (!process.WaitForExit(allowed))
            {
                process.Kill(entireProcessTree: true);
                output = $"{fileName} did not exit within {allowed.TotalSeconds:0}s and was killed.";
                return false;
            }

            output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
