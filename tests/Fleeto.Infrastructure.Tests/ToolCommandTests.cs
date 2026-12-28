using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Fleeto.Infrastructure.Security;

namespace Fleeto.Infrastructure.Tests;

/// <summary>The commands of fleeto-tool that a release manager runs: the release manifest and decrypting a backup.</summary>
public sealed class ToolCommandTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("fleeto-tool-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Manifest_names_the_lowest_version_that_runs_on_the_schema()
    {
        var installSh = Path.Combine(_folder, "install.sh");
        var manifest = Path.Combine(_folder, "manifest.json");
        await File.WriteAllTextAsync(installSh, "#");
        string[] arguments = ["release", "manifest", "--version", "9.9.9", "--image", $"web=sha256:{new string('7', 64)}", "--install-sh", installSh, "--out", manifest];

        Assert.NotEqual(0, (await RunAsync([.. arguments])).ExitCode);
        Assert.NotEqual(0, (await RunAsync([.. arguments, "--rollback-minimum-version", "9.9.10"])).ExitCode);
        Assert.False(File.Exists(manifest));

        Assert.Equal(0, (await RunAsync([.. arguments, "--rollback-minimum-version", "9.9.8"])).ExitCode);
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(manifest));
        Assert.Equal("9.9.8", json.RootElement.GetProperty("rollbackMinimumVersion").GetString());
    }

    [Fact]
    public async Task Backup_that_is_not_complete_leaves_no_file_behind()
    {
        var (privateKey, publicKey) = BackupCipher.GenerateKeyPair();
        var key = Path.Combine(_folder, "backup.key");
        var input = Path.Combine(_folder, "in");
        var output = Path.Combine(_folder, "out.dump");
        await File.WriteAllTextAsync(key, BackupCipher.EncodePrivateKey(privateKey));
        var original = RandomNumberGenerator.GetBytes(3 * BackupCipher.ChunkSize);
        using var encrypted = new MemoryStream();
        await BackupCipher.EncryptAsync(new MemoryStream(original), encrypted, publicKey);

        await File.WriteAllBytesAsync(input, encrypted.ToArray()[..^30]);
        Assert.NotEqual(0, (await RunAsync("backup", "decrypt", "--key", key, "--in", input, "--out", output)).ExitCode);
        Assert.Equal(["backup.key", "in"], Directory.GetFiles(_folder).Select(Path.GetFileName).Order());

        await File.WriteAllBytesAsync(input, encrypted.ToArray());
        var result = await RunAsync("backup", "decrypt", "--key", key, "--in", input, "--out", output);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("does not prove who made it", result.Output, StringComparison.Ordinal);
        Assert.Equal(original, await File.ReadAllBytesAsync(output));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(output));
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "fleeto-tool.dll"));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, output + await error);
    }
}
