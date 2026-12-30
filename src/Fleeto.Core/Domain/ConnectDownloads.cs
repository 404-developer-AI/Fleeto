namespace Fleeto.Core.Domain;

/// <summary>
/// The files of Fleeto Connect (0.8.0, PROXMOX-WEB.md §4) as the web image carries them below <c>Connect:FilesDirectory</c> and the release
/// manifest lists them: one per operating system the technician's PC can run.
/// </summary>
public static class ConnectDownloads
{
    /// <param name="Platform">The key in a download address: <c>windows</c> or <c>ubuntu</c>.</param>
    /// <param name="HashCommand">
    /// The command that shows the SHA-256 of the downloaded file on the PC; <c>{file}</c> is its name.
    /// </param>
    /// <param name="Path">Relative to the files directory.</param>
    /// <param name="DownloadName">The name the browser saves the file as; <c>{version}</c> is the Fleeto version.</param>
    public sealed record File(string Platform, string Label, string Path, string DownloadName, string ContentType, string HashCommand)
    {
        /// <summary>The name the browser saves the file of a version as.</summary>
        public string NameOf(string version) => DownloadName.Replace("{version}", version, StringComparison.Ordinal);

        /// <summary>The command to run in the folder of the download to see its SHA-256.</summary>
        public string HashCommandOf(string version) => HashCommand.Replace("{file}", NameOf(version), StringComparison.Ordinal);
    }

    /// <summary>
    /// The release page of a version on GitHub, which lists the SHA-256 of these files apart from the instance; null for a development build,
    /// which has none.
    /// </summary>
    public static string? ReleasePage(string version) => version.StartsWith("0.0.0", StringComparison.Ordinal)
        ? null
        : "https://github.com/404-developer-AI/Fleeto/releases/tag/v" + version;

    public static readonly IReadOnlyList<File> Files =
    [
        new("windows", "Windows 10 and 11 (x64)", "windows-amd64/fleeto-connect.exe", "fleeto-connect.exe", "application/vnd.microsoft.portable-executable",
            @"(Get-FileHash .\{file}).Hash.ToLower()"),
        new("ubuntu", "Ubuntu desktop 24.04 or newer (x64)", "linux-amd64/fleeto-connect_amd64.deb", "fleeto-connect_{version}_amd64.deb",
            "application/vnd.debian.binary-package", "sha256sum {file}"),
    ];

    public static File? Find(string platform) => Files.FirstOrDefault(f => f.Platform == platform);
}
