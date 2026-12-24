namespace Lumora.Agent.Tests;

public sealed class JavaPackageValidationTests
{
    private const string Sha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Link = "https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.9/OpenJDK21U-jre_x64_linux_hotspot_21.0.9_10.tar.gz";
    private const string Name = "OpenJDK21U-jre_x64_linux_hotspot_21.0.9_10.tar.gz";

    [Fact]
    public void Requires_matching_java_major_in_package_name()
    {
        var name = Name.Replace("OpenJDK21U", "OpenJDK17U", StringComparison.Ordinal);
        var link = Link.Replace(Name, name, StringComparison.Ordinal);
        Assert.Throws<AgentException>(() => Installer.ValidateJavaPackage(link, name, Sha256, 21, "linux", "x64"));
    }

    [Fact]
    public void Parses_complete_package_metadata()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new[] { new { binary = new { package = new { link = Link, name = Name, checksum = Sha256 } } } });

        var package = Installer.ParseJavaPackageMetadata(json, 21, "linux", "x64");

        Assert.Equal(Link, package.Link);
        Assert.Equal(Name, package.Name);
        Assert.Equal(Sha256, package.Checksum);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[]")]
    [InlineData("[{}]")]
    [InlineData("[{\"binary\":{\"package\":{\"link\":null,\"name\":\"java.tar.gz\",\"checksum\":\"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\"}}}]")]
    public void Rejects_missing_or_malformed_package_metadata(string json)
    {
        Assert.Throws<AgentException>(() => Installer.ParseJavaPackageMetadata(json, 21, "linux", "x64"));
    }

    [Fact]
    public void Accepts_secure_github_release_package_metadata()
    {
        Installer.ValidateJavaPackage(
            Link,
            Name,
            Sha256,
            21,
            "linux",
            "x64");
    }

    [Theory]
    [InlineData("http://github.com/adoptium/temurin21-binaries/releases/download/java.tar.gz", "java.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com.evil.invalid/temurin/java.tar.gz", "java.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com/malicious/java/releases/download/java.tar.gz", "java.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com:444/adoptium/temurin21-binaries/releases/download/java.tar.gz", "java.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com/adoptium/temurin21-binaries/releases/download/other.tar.gz", "java.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com/adoptium/temurin21-binaries/releases/download/java.tar.gz?mirror=other", "java.tar.gz", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com/adoptium/temurin21-binaries/releases/download/java.tar.gz", "../../agent.json", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("https://github.com/adoptium/temurin21-binaries/releases/download/java.tar.gz", "java.tar.gz", "not-a-sha256")]
    public void Rejects_untrusted_java_package_metadata(string link, string name, string checksum)
    {
        Assert.Throws<AgentException>(() => Installer.ValidateJavaPackage(link, name, checksum, 21, "linux", "x64"));
    }

    [Fact]
    public void Rejects_package_for_a_different_operating_system_or_architecture()
    {
        Assert.Throws<AgentException>(() => Installer.ValidateJavaPackage(Link, Name, Sha256, 21, "windows", "x64"));
        Assert.Throws<AgentException>(() => Installer.ValidateJavaPackage(Link, Name, Sha256, 21, "linux", "aarch64"));
    }

    [Fact]
    public void ArchivePayloadBudget_Accepts_entries_within_limits()
    {
        var budget = new Installer.ArchivePayloadBudget(maxBytes: 100, maxEntries: 2);

        budget.Add(40);
        budget.Add(60);
    }

    [Theory]
    [InlineData(-1, 100, 2)]
    [InlineData(101, 100, 2)]
    public void ArchivePayloadBudget_Rejects_negative_or_oversized_entries(long entryLength, long maxBytes, int maxEntries)
    {
        var budget = new Installer.ArchivePayloadBudget(maxBytes, maxEntries);

        Assert.Throws<AgentException>(() => budget.Add(entryLength));
    }

    [Fact]
    public void ArchivePayloadBudget_Rejects_cumulative_size_over_limit()
    {
        var budget = new Installer.ArchivePayloadBudget(maxBytes: 100, maxEntries: 3);
        budget.Add(75);

        Assert.Throws<AgentException>(() => budget.Add(26));
    }

    [Fact]
    public void ArchivePayloadBudget_Rejects_too_many_entries_including_empty_files()
    {
        var budget = new Installer.ArchivePayloadBudget(maxBytes: 100, maxEntries: 1);
        budget.Add(0);

        Assert.Throws<AgentException>(() => budget.Add(0));
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("folder/../../outside.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\outside.dll")]
    [InlineData("\\\\server\\share\\outside.dll")]
    public void Rejects_archive_paths_that_escape_the_install_directory(string entryPath)
    {
        Assert.Throws<AgentException>(() => Installer.ValidateArchiveEntryPath(entryPath));
    }

    [Theory]
    [InlineData("bin/java")]
    [InlineData("lib/server/libjvm.so")]
    [InlineData("legal/README")]
    public void Accepts_relative_archive_paths(string entryPath)
    {
        Installer.ValidateArchiveEntryPath(entryPath);
    }

    [Fact]
    public void Accepts_relative_symlink_targets_that_stay_inside_staging_root()
    {
        Installer.ValidateArchiveLinkTarget("jdk/lib/alias", "../server/libjvm.so", symbolicLink: true);
    }

    [Theory]
    [InlineData("../../../../outside", true)]
    [InlineData("/etc/passwd", true)]
    [InlineData("../outside", false)]
    [InlineData("C:\\Windows\\outside.dll", true)]
    public void Rejects_archive_link_targets_that_escape_or_are_absolute(string target, bool symbolicLink)
    {
        Assert.Throws<AgentException>(() =>
            Installer.ValidateArchiveLinkTarget("jdk/lib/alias", target, symbolicLink));
    }
}
