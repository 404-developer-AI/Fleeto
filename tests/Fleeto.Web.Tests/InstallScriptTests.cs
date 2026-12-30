using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fleeto.Infrastructure.Security;
using Fleeto.Web.Services;

namespace Fleeto.Web.Tests;

/// <summary>
/// Runs the real install commands with a release on disk instead of a web server: the agent starts only when the release manifest has a
/// valid signature of the install key and lists its SHA-256, and the token reaches it in a file, never on a command line.
/// The Windows part runs on Windows only; the Linux part wherever there is an sh.
/// </summary>
public sealed class InstallScriptTests : IDisposable
{
    private const string Fingerprint = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string WebBaseUrl = "https://rmm.example.com";

    private static readonly RSA Key = RSA.Create(3072);
    private static readonly InstallKey PublicKey = InstallKey.Parse(Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo()))!;

    private readonly string _root = Directory.CreateTempSubdirectory("fleeto-install-").FullName;
    private readonly string _token = EnrollmentTokens.Create().Item1;

    private string Served => Path.Combine(_root, "served");

    private string LogFile => Path.Combine(_root, "log.txt");

    private string Log => File.Exists(LogFile) ? File.ReadAllText(LogFile) : string.Empty;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // A virus scanner can hold a program that just ran; the temp folder is cleaned up anyway.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>What can be wrong with a release, and part of the message the command then ends with (null: the agent starts).</summary>
    public static TheoryData<string, string?> Releases => new()
    {
        { "valid", null },
        { "product fleeto", null },
        { "other program", "not the one in the signed list" },
        { "changed manifest", "not signed by Fleeto" },
        { "other key", "not signed by Fleeto" },
        { "other hash algorithm", "not signed by Fleeto" },
        { "damaged signature", "not signed by Fleeto" },
        { "empty signature", "not signed by Fleeto" },
        { "no signature", "could not be downloaded" },
        { "no manifest", "could not be downloaded" },
        { "status host", "not signed by Fleeto" },
        { "other format", "not signed by Fleeto" },
        { "without this platform", "not signed by Fleeto" }
    };

    private void WriteRelease(string scenario, byte[] program)
    {
        Directory.CreateDirectory(Served);
        var sha = Convert.ToHexStringLower(SHA256.HashData(program));
        var other = Convert.ToHexStringLower(SHA256.HashData("another program"u8));
        object Binary(string component, string platform, string architecture, string hash) => new
        {
            component,
            platform,
            architecture,
            file = $"{platform}-{architecture}/fleeto-{component}{(platform == "windows" ? ".exe" : string.Empty)}",
            sha256 = hash,
            size = program.Length
        };
        var binaries = new List<object>
        {
            Binary("watchdog", "windows", "amd64", other), Binary("watchdog", "linux", "amd64", other),
            Binary("agent", "windows", "arm64", other), Binary("agent", "linux", "arm64", other)
        };
        if (scenario != "without this platform")
        {
            binaries.Add(Binary("agent", "windows", "amd64", sha));
            binaries.Add(Binary("agent", "linux", "amd64", sha));
        }

        var fields = new Dictionary<string, object?>
        {
            ["formatVersion"] = scenario == "other format" ? 2 : 1,
            ["version"] = "0.9.2",
            ["images"] = new Dictionary<string, string> { ["web"] = "sha256:" + other },
            ["agentBinaries"] = binaries
        };
        if (scenario is "status host" or "product fleeto")
        {
            fields["product"] = scenario == "status host" ? "status-host" : "fleeto";
        }

        var manifest = JsonSerializer.SerializeToUtf8Bytes(fields, new JsonSerializerOptions { WriteIndented = true });
        using var otherKey = RSA.Create(3072);
        var signature = (scenario == "other key" ? otherKey : Key).SignData(manifest,
            scenario == "other hash algorithm" ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (scenario == "damaged signature")
        {
            signature[200] ^= 1;
        }

        if (scenario == "changed manifest")
        {
            manifest = [.. manifest, (byte)'\n'];
        }

        if (scenario == "other program")
        {
            program = [.. program, (byte)'\n'];
        }

        if (scenario != "no manifest")
        {
            File.WriteAllBytes(Path.Combine(Served, "manifest.json"), manifest);
        }

        if (scenario != "no signature")
        {
            File.WriteAllText(Path.Combine(Served, "manifest.json.installsig"),
                scenario == "empty signature" ? string.Empty : Convert.ToBase64String(signature) + "\n");
        }

        File.WriteAllBytes(Path.Combine(Served, "windows-amd64"), program);
        File.WriteAllBytes(Path.Combine(Served, "linux-amd64"), program);
    }

    private void AssertOutcome(int exitCode, string output, string? problem)
    {
        if (problem is null)
        {
            Assert.True(exitCode == 0, output);
            Assert.Contains("agent: install --server agents.rmm.example.com:443 --token-file ", Log);
            Assert.Contains($"--ca-fingerprint {Fingerprint}", Log);
            Assert.Contains("token file: " + _token, Log);
        }
        else
        {
            Assert.NotEqual(0, exitCode);
            // Windows PowerShell wraps its errors at the width of the window.
            Assert.Contains(problem.Replace(" ", string.Empty), string.Concat(output.Where(c => !char.IsWhiteSpace(c))));
            Assert.DoesNotContain("agent: ", Log);
        }

        Assert.DoesNotContain(Log.Split('\n'), line => line.Contains(_token, StringComparison.Ordinal) && !line.StartsWith("token file: ", StringComparison.Ordinal));
    }

    // Linux

    private static string? Shell => OperatingSystem.IsWindows()
        ? new[] { @"C:\Program Files\Git\bin\sh.exe" }.FirstOrDefault(File.Exists)
        : "/bin/sh";

    private static readonly byte[] LinuxAgent = Encoding.UTF8.GetBytes(
        "#!/bin/sh\necho \"agent: $*\" >>\"$FLEETO_TEST_LOG\"\necho \"token file: $(cat \"$5\")\" >>\"$FLEETO_TEST_LOG\"\n");

    private (int ExitCode, string Output) RunLinux(string command, bool openssl = true)
    {
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        void Stub(string name, string body)
        {
            var path = Path.Combine(bin, name);
            File.WriteAllText(path, "#!/bin/sh\necho \"" + name + ": $*\" >>\"$FLEETO_TEST_LOG\"\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        Stub("sudo", "exec \"$@\"");
        Stub("id", "echo 0");
        Stub("uname", "echo x86_64");
        Stub("mkdir", ":");
        Stub("mktemp", "/bin/mkdir \"$FLEETO_TEST_ROOT/work\" && echo \"$FLEETO_TEST_ROOT/work\"");
        Stub("curl", "[ \"$1\" = -fsS ] && [ \"$3\" = -o ] && cp \"$FLEETO_TEST_ROOT/served/${2##*/}\" \"$4\"");
        var script = Path.Combine(_root, "command.sh");
        File.WriteAllText(script, """
            FLEETO_TEST_ROOT=$(cd "$(dirname "$0")" && pwd)
            FLEETO_TEST_LOG=$FLEETO_TEST_ROOT/log.txt
            export FLEETO_TEST_ROOT FLEETO_TEST_LOG
            PATH=$FLEETO_TEST_ROOT/bin:$PATH

            """.ReplaceLineEndings("\n") + (openssl ? command : command.Replace("command -v openssl", "command -v openssl-is-not-here", StringComparison.Ordinal)) + "\n");
        return Run(Shell!, [script.Replace('\\', '/')]);
    }

    [Theory]
    [MemberData(nameof(Releases))]
    public void The_linux_command_starts_only_the_agent_of_the_signed_list(string scenario, string? problem)
    {
        if (Shell is null)
        {
            return;
        }

        WriteRelease(scenario, LinuxAgent);
        var (exitCode, output) = RunLinux(InstallCommand.Build(WebBaseUrl, "agents.rmm.example.com", 443, _token, Fingerprint, PublicKey).Linux);
        AssertOutcome(exitCode, output, problem);
        Assert.False(Directory.Exists(Path.Combine(_root, "work")), "The download was left behind.");
    }

    [Fact]
    public void The_linux_command_names_the_package_when_openssl_is_missing()
    {
        if (Shell is null)
        {
            return;
        }

        WriteRelease("valid", LinuxAgent);
        var (exitCode, output) = RunLinux(InstallCommand.Build(WebBaseUrl, "agents.rmm.example.com", 443, _token, Fingerprint, PublicKey).Linux, openssl: false);
        AssertOutcome(exitCode, output, "Install the package openssl");
        Assert.DoesNotContain("curl: ", Log);
    }

    [Fact]
    public void Without_an_install_key_the_linux_command_installs_without_a_list_and_still_hides_the_token()
    {
        if (Shell is null)
        {
            return;
        }

        WriteRelease("no manifest", LinuxAgent);
        var commands = InstallCommand.Build(WebBaseUrl, "agents.rmm.example.com", 443, _token, Fingerprint, null);
        Assert.False(commands.ProgramChecked);
        var (exitCode, output) = RunLinux(commands.Linux);
        AssertOutcome(exitCode, output, null);
        Assert.DoesNotContain("manifest", Log);
    }

    // Windows

    private static readonly Lazy<byte[]> WindowsAgent = new(() =>
    {
        // A small program that writes down its arguments and the content of the token file.
        var directory = Directory.CreateTempSubdirectory("fleeto-agent-stub-").FullName;
        try
        {
            var exe = Path.Combine(directory, "stub.exe");
            var script = Path.Combine(directory, "build.ps1");
            File.WriteAllText(script, "Add-Type -OutputType ConsoleApplication -OutputAssembly '" + exe + "' -TypeDefinition @'\n" + """
                using System; using System.IO;
                public static class Stub { public static int Main(string[] a) {
                  var log = Environment.GetEnvironmentVariable("FLEETO_TEST_LOG");
                  File.AppendAllText(log, "agent: " + string.Join(" ", a) + "\ntoken file: " + File.ReadAllText(a[4]).Trim() + "\n");
                  var code = Environment.GetEnvironmentVariable("FLEETO_TEST_EXIT"); return code == null ? 0 : int.Parse(code); } }
                """ + "\n'@\n");
            var (exitCode, output) = Run("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", script]);
            Assert.True(exitCode == 0 && File.Exists(exe), output);
            return File.ReadAllBytes(exe);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    });

    /// <summary>Runs a script of an install command in Windows PowerShell, as the user of the test instead of an administrator.</summary>
    private (int ExitCode, string Output) RunWindows(string script, int agentExitCode = 0)
    {
        const string sddl = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
        Assert.Contains(sddl, script);
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        script = script.Replace(sddl, $"D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;{sid})", StringComparison.Ordinal)
            .Replace("IsInRole(544)", "IsInRole(545)", StringComparison.Ordinal);
        Directory.CreateDirectory(Path.Combine(_root, "programs"));
        File.WriteAllText(Path.Combine(_root, "install.ps1"), script);
        File.WriteAllText(Path.Combine(_root, "token.txt"), _token);
        var wrapper = Path.Combine(_root, "wrapper.ps1");
        File.WriteAllText(wrapper, """
            $env:ProgramFiles = Join-Path $PSScriptRoot 'programs'
            $env:PROCESSOR_ARCHITECTURE = 'AMD64'
            $env:PROCESSOR_ARCHITEW6432 = ''
            $env:FLEETO_TEST_LOG = Join-Path $PSScriptRoot 'log.txt'
            function Invoke-WebRequest([switch]$UseBasicParsing, [string]$Uri, [string]$OutFile) {
              [IO.File]::AppendAllText($env:FLEETO_TEST_LOG, "download: $Uri`n")
              Copy-Item -LiteralPath (Join-Path (Join-Path $PSScriptRoot 'served') ($Uri -split '/')[-1]) -Destination $OutFile -ErrorAction Stop
            }

            """ + $"$env:FLEETO_TEST_EXIT = '{agentExitCode}'\n& (Join-Path $PSScriptRoot 'install.ps1')\nexit $LASTEXITCODE\n");
        return Run("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", wrapper]);
    }

    [Theory]
    [MemberData(nameof(Releases))]
    public void The_windows_command_and_the_package_start_only_the_agent_of_the_signed_list(string scenario, string? problem)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WriteRelease(scenario, WindowsAgent.Value);
        foreach (var script in new[]
                 {
                     InstallCommand.Build(WebBaseUrl, "agents.rmm.example.com", 443, _token, Fingerprint, PublicKey).Windows,
                     InstallCommand.BuildDeploymentPackage(WebBaseUrl, "agents.rmm.example.com", 443, Fingerprint, PublicKey).InstallScript
                 })
        {
            File.Delete(LogFile);
            var (exitCode, output) = RunWindows(script);
            AssertOutcome(exitCode, output, problem);
            Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_root, "programs")));
        }
    }

    [Fact]
    public void Windows_reports_a_failed_install_and_works_without_an_install_key()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WriteRelease("no manifest", WindowsAgent.Value);
        var command = InstallCommand.Build(WebBaseUrl, "agents.rmm.example.com", 443, _token, Fingerprint, null).Windows;
        var (exitCode, output) = RunWindows(command);
        AssertOutcome(exitCode, output, null);
        Assert.DoesNotContain("manifest", Log);

        (exitCode, output) = RunWindows(command, agentExitCode: 7);
        Assert.NotEqual(0, exitCode);
        Assert.Contains("exit code 7", string.Join(' ', output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));

        // Intune reads the exit code of the package.
        var package = InstallCommand.BuildDeploymentPackage(WebBaseUrl, "agents.rmm.example.com", 443, Fingerprint, null);
        Assert.False(package.ProgramChecked);
        (exitCode, _) = RunWindows(package.InstallScript, agentExitCode: 7);
        Assert.Equal(7, exitCode);
    }

    /// <summary>
    /// Windows PowerShell writes a script that names certain classes to its log by itself, and every user can read that log. The rule is its
    /// own, so it is asked.
    /// </summary>
    [Fact]
    public void Windows_powershell_does_not_log_the_command_with_the_token_by_itself()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        File.WriteAllText(Path.Combine(_root, "command.ps1"),
            InstallCommand.Build(WebBaseUrl, "agents.rmm.example.com", 443, _token, Fingerprint, PublicKey).Windows);
        var check = Path.Combine(_root, "check.ps1");
        File.WriteAllText(check, """
            $method = [ScriptBlock].GetMethod('CheckSuspiciousContent', [Reflection.BindingFlags]'NonPublic,Static')
            if (-not $method) { 'no such rule'; exit 3 }
            foreach ($text in @('[Security.Cryptography.RSA]::Create()', [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'command.ps1')))) {
              $ast = [Management.Automation.Language.Parser]::ParseInput($text, [ref]$null, [ref]$null)
              'found:' + $method.Invoke($null, @($ast))
            }
            """);
        var (exitCode, output) = Run("powershell.exe", ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", check]);
        Assert.True(exitCode == 0, output);
        Assert.Equal(["found:Cryptography", "found:"], output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void Only_an_rsa_key_of_3072_bits_is_an_install_key()
    {
        Assert.Null(InstallKey.Parse(null));
        Assert.Null(InstallKey.Parse(" "));
        using var small = RSA.Create(2048);
        using var curve = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        foreach (var value in new[]
                 {
                     "not base64!", Convert.ToBase64String([1, 2, 3]), Convert.ToBase64String(small.ExportSubjectPublicKeyInfo()),
                     Convert.ToBase64String(curve.ExportSubjectPublicKeyInfo()), Convert.ToBase64String([.. Key.ExportSubjectPublicKeyInfo(), 0])
                 })
        {
            Assert.Throws<FormatException>(() => InstallKey.Parse(value));
        }
    }

    private static (int ExitCode, string Output) Run(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60_000), "The command did not end.");
        return (process.ExitCode, output + error.GetAwaiter().GetResult());
    }
}
