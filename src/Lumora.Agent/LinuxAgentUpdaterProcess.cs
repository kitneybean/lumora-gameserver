using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Lumora.Agent;

internal static class LinuxAgentUpdaterProcess
{
    private static readonly Regex VersionTag = new("^v[0-9]{1,6}\\.[0-9]{1,6}\\.[0-9]{1,6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrWhiteSpace(version) && VersionTag.IsMatch(version);

    public static ProcessStartInfo CreateStartInfo(string sudo, string helper, string version)
    {
        if (!IsValidVersion(version))
            throw new ArgumentException("Version must be a stable vMAJOR.MINOR.PATCH tag.", nameof(version));

        var start = new ProcessStartInfo(sudo)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-n");
        start.ArgumentList.Add(helper);
        start.ArgumentList.Add(version);
        return start;
    }
}
