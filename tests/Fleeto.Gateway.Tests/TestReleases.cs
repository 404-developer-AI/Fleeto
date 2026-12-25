using System.Security.Cryptography;
using System.Text;
using Fleeto.Gateway.Releases;
using Fleeto.Infrastructure.Security;

namespace Fleeto.Gateway.Tests;

/// <summary>Puts a signed release with one agent binary where the catalog of a harness reads it.</summary>
public static class TestReleases
{
    /// <summary>Returns the version of the release; the caller loads it.</summary>
    public static string Install(GatewayHarness harness, string file, int size = 200_000)
    {
        var version = $"9.{RandomNumberGenerator.GetInt32(1, 60000)}.{RandomNumberGenerator.GetInt32(1, 60000)}";
        var binary = RandomNumberGenerator.GetBytes(size);
        foreach (var directory in new[] { harness.ReleaseDirectory, harness.BinariesDirectory })
        {
            var path = Path.Combine(directory, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, binary);
        }

        var manifest = Encoding.UTF8.GetBytes($$"""
            {"formatVersion":1,"version":"{{version}}","agentBinaries":[
              {"component":"agent","platform":"windows","architecture":"amd64","file":"{{file}}","sha256":"{{Convert.ToHexStringLower(SHA256.HashData(binary))}}","size":{{binary.Length}}}]}
            """);
        var target = Path.Combine(harness.ReleaseDirectory, ReleaseCatalog.ManifestFileName);
        File.WriteAllBytes(target, manifest);
        File.WriteAllBytes(target + ".sig", Ed25519.SignRaw(GatewayHarness.ReleaseKey.Private, manifest));
        return version;
    }
}
