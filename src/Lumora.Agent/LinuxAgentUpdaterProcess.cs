using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Lumora.Agent;

internal static class LinuxAgentUpdaterProcess
{
    private static readonly Regex VersionTag = new("^v[0-9]{1,6}\\.[0-9]{1,6}\\.[0-9]{1,6}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex ServiceName = new("^lumora-agent(?:-[a-z0-9-]+)?\\.service$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrWhiteSpace(version) && VersionTag.IsMatch(version);

    public static bool IsValidServiceName(string? service) =>
        !string.IsNullOrWhiteSpace(service) && ServiceName.IsMatch(service);

    public static string? CurrentServiceName()
    {
        try
        {
            foreach (var line in File.ReadLines("/proc/self/cgroup"))
            {
                if (ServiceNameFromCgroupLine(line) is { } candidate)
                    return candidate;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    public static string? ServiceNameFromCgroupLine(string line)
    {
        var path = line[(line.LastIndexOf(':') + 1)..];
        var candidate = path[(path.LastIndexOf('/') + 1)..];
        return IsValidServiceName(candidate) ? candidate : null;
    }

    public static ProcessStartInfo CreateStartInfo(string sudo, string helper, string version, string service)
    {
        if (!IsValidVersion(version))
            throw new ArgumentException("Version must be a stable vMAJOR.MINOR.PATCH tag.", nameof(version));
        if (!IsValidServiceName(service))
            throw new ArgumentException("Service must be a Lumora agent systemd unit.", nameof(service));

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
        start.ArgumentList.Add(service);
        return start;
    }
}
