using System.Text.RegularExpressions;

namespace Fleeto.Web.Services;

/// <summary>
/// Builds the one-line install command shown once after a token is created, for every platform an agent runs on, and the package for
/// Intune. They download the agent from this instance and install it with the gateway address, the token and the SHA-256 fingerprint of
/// the instance CA.
/// <para>
/// <b>The token is on no command line.</b> Every user of an endpoint can read the arguments of the processes on it (Linux) or the log in
/// which Windows PowerShell keeps its own command line. So the Windows command runs in the PowerShell it is pasted into, the Linux command
/// goes to sh through its input, and both hand the token to the agent in a file only administrators can read. Windows also writes a
/// command that names certain .NET classes, such as those for cryptography, to a log every user can read; the Windows command names none.
/// </para>
/// <para>
/// <b>The first program is checked.</b> With an <see cref="InstallKey"/> the agent is started only when the signature of the release
/// manifest verifies with the key in the command and the manifest lists the SHA-256 of the file. Nobody but an administrator can change
/// the file between the check and the start.
/// </para>
/// </summary>
public static partial class InstallCommand
{
    /// <summary>The platform directories the instance serves agent binaries for; the same names as in the release manifest.</summary>
    public static readonly IReadOnlyList<string> Platforms = ["windows-amd64", "windows-arm64", "linux-amd64", "linux-arm64"];

    /// <summary>The file name the install script of a deployment package reads the token from (0.9.0).</summary>
    public const string DeploymentTokenFile = "token.txt";

    /// <summary>The agent executable on Windows, which an Intune detection rule checks for.</summary>
    public const string WindowsAgentPath = @"C:\Program Files\Fleeto\Agent\fleeto-agent.exe";

    private const string ListMissing =
        "The signed list of programs of this Fleeto release could not be downloaded, so the agent cannot be checked. Nothing was installed. Try again later.";

    private const string ListRefused =
        "The list of programs from this web address is not signed by Fleeto. Nothing was installed. Report this to the administrator of Fleeto.";

    private const string ProgramRefused =
        "The downloaded agent is not the one in the signed list of this Fleeto release. Nothing was started. Try again; report it to the administrator of Fleeto when it stays.";

    /// <param name="installKey">The key to check the agent with, or null in a build without one: the agent then runs unchecked.</param>
    public static InstallCommands Build(string webBaseUrl, string agentHostName, int agentPort, string token, string caFingerprint, InstallKey? installKey)
    {
        var (downloadBase, server, fingerprint) = Validate(webBaseUrl, agentHostName, agentPort, caFingerprint);
        if (!TokenPattern().IsMatch(token))
        {
            throw new ArgumentException("The token has an unexpected format.", nameof(token));
        }

        return new InstallCommands(
            BuildWindows(downloadBase, server, token, fingerprint, installKey),
            BuildLinux(downloadBase, server, token, fingerprint, installKey), installKey is not null);
    }

    private static (string DownloadBase, string Server, string Fingerprint) Validate(string webBaseUrl, string agentHostName, int agentPort,
        string caFingerprint)
    {
        if (!Uri.TryCreate(webBaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("https" or "http"))
        {
            throw new ArgumentException("The web base URL is not an absolute http(s) URL.", nameof(webBaseUrl));
        }

        var downloadBase = webBaseUrl.TrimEnd('/') + "/agent/download/";
        if (!DownloadUrlPattern().IsMatch(downloadBase))
        {
            throw new ArgumentException("The web base URL contains characters that are not allowed.", nameof(webBaseUrl));
        }

        if (!HostNamePattern().IsMatch(agentHostName))
        {
            throw new ArgumentException("The agent host name contains characters that are not allowed.", nameof(agentHostName));
        }

        if (agentPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(agentPort));
        }

        if (!FingerprintPattern().IsMatch(caFingerprint))
        {
            throw new ArgumentException("The CA fingerprint must be 64 hexadecimal characters.", nameof(caFingerprint));
        }

        return (downloadBase, $"{agentHostName}:{agentPort}", caFingerprint.ToLowerInvariant());
    }

    private static string BuildWindows(string downloadBase, string server, string token, string fingerprint, InstallKey? installKey)
    {
        string[] before =
        [
            "$ErrorActionPreference = 'Stop'",
            "if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(544)) { throw 'Run this in PowerShell as administrator.' }",
            .. WindowsPreparation(downloadBase)
        ];
        string[] body =
        [
            .. WindowsDownload(installKey),
            "$t = Join-Path $d 'token.txt'",
            "[IO.File]::WriteAllText($t, " + Quote(token) + ")",
            WindowsInstall(server, "$t", fingerprint),
            "$code = $LASTEXITCODE"
        ];
        // Runs in the PowerShell it is pasted into: no exit, which would close that window.
        return "& { " + string.Join("; ", before) + "; try { " + string.Join("; ", body) + " } finally { " + WindowsCleanup + " }; " +
               "if ($code -ne 0) { throw ('The Fleeto agent was not installed (exit code ' + $code + '). The lines above say why.') } }";
    }

    private const string WindowsCleanup = "Remove-Item -LiteralPath $d -Recurse -Force -ErrorAction SilentlyContinue";

    private static string[] WindowsPreparation(string downloadBase) =>
    [
        "$ProgressPreference = 'SilentlyContinue'",
        // A 32-bit PowerShell, which Intune uses, reports x86 on a 64-bit or ARM64 Windows.
        "$arch = if ($env:PROCESSOR_ARCHITEW6432) { $env:PROCESSOR_ARCHITEW6432 } else { $env:PROCESSOR_ARCHITECTURE }",
        "$a = if ($arch -eq 'ARM64') { 'arm64' } else { 'amd64' }",
        "[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12",
        // A new folder below Program Files: the temp folder is open to every user of the endpoint. New-Item without -Force fails when the
        // folder exists.
        "$d = Join-Path $env:ProgramFiles ('Fleeto-install-' + [guid]::NewGuid().ToString('N'))",
        "New-Item -ItemType Directory -Path $d | Out-Null",
        "$p = Join-Path $d 'fleeto-agent.exe'",
        "$u = " + Quote(downloadBase),
        "$code = 1"
    ];

    /// <summary>Closes the folder for everybody but SYSTEM and administrators, downloads the agent and, with a key, checks it.</summary>
    private static string[] WindowsDownload(InstallKey? installKey)
    {
        string[] protect =
        [
            "$acl = New-Object Security.AccessControl.DirectorySecurity",
            "$acl.SetSecurityDescriptorSddlForm('D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)', 'Access')",
            "Set-Acl -LiteralPath $d -AclObject $acl"
        ];
        const string download = "Invoke-WebRequest -UseBasicParsing -Uri ($u + 'windows-' + $a) -OutFile $p";
        if (installKey is null)
        {
            return [.. protect, download];
        }

        // RSA PKCS#1 v1.5 in whole numbers: the signature to the power 65537 has to be exactly the padded SHA-256 of the manifest. With the
        // classes of .NET for it the whole command, token included, would end up in the PowerShell log (see the class).
        return
        [
            .. protect,
            "$m = Join-Path $d 'manifest.json'",
            "try { Invoke-WebRequest -UseBasicParsing -Uri ($u + 'manifest.json') -OutFile $m; " +
            "Invoke-WebRequest -UseBasicParsing -Uri ($u + 'manifest.json.installsig') -OutFile ($m + '.installsig') } catch { throw " + Quote(ListMissing) + " }",
            "$refused = " + Quote(ListRefused),
            "$s = [IO.File]::ReadAllText($m + '.installsig').Trim()",
            "if ($s.Length -ne " + SignatureCharacters + ") { throw $refused }",
            "$v = [bigint]0",
            "foreach ($c in $s.ToCharArray()) { $i = 'ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/'.IndexOf($c); " +
            "if ($i -lt 0) { throw $refused }; $v = $v * 64 + $i }",
            "$n = [bigint]::Parse('0" + installKey.ModulusHex + "', 'AllowHexSpecifier')",
            "$w = [bigint]::Parse('0001' + ('ff' * " + PaddingBytes + ") + '00" + Sha256DigestInfo +
            "' + (Get-FileHash -LiteralPath $m -Algorithm SHA256).Hash, 'AllowHexSpecifier')",
            "if ($v -ge $n -or [bigint]::ModPow($v, 65537, $n) -ne $w) { throw $refused }",
            "$j = [IO.File]::ReadAllText($m) | ConvertFrom-Json",
            "$e = @($j.agentBinaries | Where-Object { $_.component -eq 'agent' -and $_.file -eq ('windows-' + $a + '/fleeto-agent.exe') })",
            "if ($j.formatVersion -ne 1 -or ($j.product -and $j.product -ne 'fleeto') -or $e.Count -ne 1) { throw $refused }",
            download,
            "if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -ne $e[0].sha256) { throw " + Quote(ProgramRefused) + " }"
        ];
    }

    /// <summary>The base64 length of a signature: 384 bytes, so no padding.</summary>
    private const int SignatureCharacters = InstallKey.KeyBits / 8 / 3 * 4;

    /// <summary>The DER of the DigestInfo of a SHA-256 hash up to the hash itself (RFC 8017, §9.2).</summary>
    private const string Sha256DigestInfo = "3031300d060960864801650304020105000420";

    /// <summary>The ff bytes between 00 01 and 00: the key size without those three, the 19 bytes of the DigestInfo and the hash.</summary>
    private const int PaddingBytes = (InstallKey.KeyBits / 8) - 3 - 19 - 32;

    private static string WindowsInstall(string server, string tokenFile, string fingerprint) =>
        "& $p install --server " + Quote(server) + " --token-file " + tokenFile + " --ca-fingerprint " + Quote(fingerprint);

    /// <summary>
    /// The Linux command: it picks the architecture, downloads with curl or wget, and runs the installer from a directory under /opt that
    /// only root can read, because /tmp is mounted without exec permission on hardened systems. What was downloaded is removed afterwards,
    /// whether the install succeeds or not. It runs through sudo where sudo exists and as is where it does not, such as on Proxmox VE,
    /// where the shell is root and has no sudo; a user who is not root there gets a message instead of a failed install.
    /// <para>
    /// The script is one argument of printf, which is part of the shell and no process, so it contains no single quote of its own. It is
    /// a function that gets no input, so nothing it starts reads the rest of the script.
    /// </para>
    /// </summary>
    private static string BuildLinux(string downloadBase, string server, string token, string fingerprint, InstallKey? installKey)
    {
        List<string> script =
        [
            "set -e",
            "stop() { echo \"$1\" >&2; exit 1; }",
            "fetch() { if command -v curl >/dev/null; then curl -fsS \"$1\" -o \"$2\"; else wget -q \"$1\" -O \"$2\"; fi; }",
            "if [ \"$(id -u)\" != 0 ]; then stop \"Run this as root or with sudo.\"; fi",
            "case \"$(uname -m)\" in x86_64) a=amd64;; aarch64|arm64) a=arm64;; *) stop \"Fleeto has no Linux agent for $(uname -m).\";; esac"
        ];
        if (installKey is not null)
        {
            script.Add("command -v openssl >/dev/null || stop \"The agent is checked with openssl before it runs, and openssl is not installed. " +
                       "Install the package openssl (apt install openssl, or dnf install openssl), then run this command again.\"");
        }

        script.AddRange(
        [
            "o=$(umask)",
            "umask 077",
            // Synology DSM has no /opt (0.8.0); everywhere else it exists already.
            "mkdir -p /opt",
            "d=$(mktemp -d /opt/.fleeto-install.XXXXXX)",
            "trap \"rm -rf $d\" EXIT",
            "trap \"exit 1\" HUP INT TERM",
            "u=\"" + downloadBase + "\""
        ]);
        if (installKey is not null)
        {
            var lines = installKey.PublicKeyInfo.Chunk(64).Select(line => "\"" + new string(line) + "\"");
            script.AddRange(
            [
                "m=\"$d/manifest.json\"",
                "{ fetch \"${u}manifest.json\" \"$m\" && fetch \"${u}manifest.json.installsig\" \"$m.installsig\"; } || stop \"" + ListMissing + "\"",
                "refused=\"" + ListRefused + "\"",
                "printf \"%s\\n\" \"-----BEGIN PUBLIC KEY-----\" " + string.Join(' ', lines) + " \"-----END PUBLIC KEY-----\" >\"$d/key.pem\"",
                "tr -d \" \\r\\n\" <\"$m.installsig\" | openssl base64 -d -A >\"$d/sig\" || stop \"$refused\"",
                "[ \"$(openssl dgst -sha256 -verify \"$d/key.pem\" -signature \"$d/sig\" \"$m\" 2>/dev/null)\" = \"Verified OK\" ] || stop \"$refused\"",
                // Without white space every entry of the manifest is one line once it is split at its braces; no name or value in it has a brace.
                "j=$(tr -d \" \\t\\r\\n\" <\"$m\")",
                "case \"$j\" in *\"\\\"formatVersion\\\":1,\"*) ;; *) stop \"$refused\";; esac",
                "case \"$j\" in *\"\\\"product\\\":\\\"fleeto\\\"\"*) ;; *\"\\\"product\\\":\"*) stop \"$refused\";; esac",
                "h=$(printf \"%s\\n\" \"$j\" | tr \"{}\" \"\\n\\n\" | grep \"\\\"component\\\":\\\"agent\\\"\" | grep \"\\\"file\\\":\\\"linux-$a/fleeto-agent\\\"\" | " +
                "sed -n \"s/.*\\\"sha256\\\":\\\"\\([0-9a-f]*\\)\\\".*/\\1/p\")",
                "[ \"${#h}\" = 64 ] || stop \"$refused\""
            ]);
        }

        script.Add("fetch \"${u}linux-$a\" \"$d/fleeto-agent\"");
        if (installKey is not null)
        {
            script.Add("[ \"$(openssl dgst -sha256 \"$d/fleeto-agent\" | sed \"s/.*= *//\")\" = \"$h\" ] || stop \"" + ProgramRefused + "\"");
        }

        script.AddRange(
        [
            "chmod 700 \"$d/fleeto-agent\"",
            "printf \"%s\\n\" \"" + token + "\" >\"$d/token\"",
            // The installer sets its own permissions and expects the umask of the administrator, as before.
            "umask \"$o\"",
            "\"$d/fleeto-agent\" install --server " + server + " --token-file \"$d/token\" --ca-fingerprint " + fingerprint
        ]);
        return "printf '%s\\n' 'install_fleeto() { " + string.Join("; ", script) + "; }; install_fleeto </dev/null' | $(command -v sudo) sh";
    }

    /// <summary>
    /// The install script of a package for Intune with a deployment token (0.9.0). It holds no token: it reads token.txt next to it, so
    /// the token never appears on a command line, which Intune writes to its log on the device. The exit code of the agent is the exit code
    /// of the script, which Intune reports. With an install key the package only ever starts an agent of a release signed with that key,
    /// whoever serves the web address by then; replacing the key means building the package again.
    /// </summary>
    public static DeploymentPackage BuildDeploymentPackage(string webBaseUrl, string agentHostName, int agentPort, string caFingerprint,
        InstallKey? installKey)
    {
        var (downloadBase, server, fingerprint) = Validate(webBaseUrl, agentHostName, agentPort, caFingerprint);
        string[] body =
        [
            .. WindowsDownload(installKey),
            WindowsInstall(server, "(Join-Path $PSScriptRoot " + Quote(DeploymentTokenFile) + ")", fingerprint),
            "$code = $LASTEXITCODE"
        ];
        var script = string.Join("\r\n",
        [
            "# Fleeto agent installation for Intune (Win32 app). Keep token.txt with the deployment token next to this script.",
            installKey is null
                ? "# This script does not check the agent it downloads before it runs it."
                : "# It starts the downloaded agent only when the release it belongs to is signed with the install key of Fleeto.",
            "$ErrorActionPreference = 'Stop'",
            .. WindowsPreparation(downloadBase),
            "try {",
            .. body.Select(line => "  " + line),
            "} finally {",
            "  " + WindowsCleanup,
            "}",
            "exit $code",
            string.Empty
        ]);
        return new DeploymentPackage(script, "powershell.exe -NoProfile -ExecutionPolicy Bypass -File install.ps1", WindowsAgentPath, installKey is not null);
    }

    /// <summary>A PowerShell single-quoted string literal.</summary>
    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    [GeneratedRegex("^[A-Za-z0-9.-]{1,255}$")]
    private static partial Regex HostNamePattern();

    [GeneratedRegex("^[A-Za-z0-9_-]{10,200}$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$")]
    private static partial Regex FingerprintPattern();

    /// <summary>The download URL ends up in a shell and a PowerShell command, so only plain URL characters are allowed.</summary>
    [GeneratedRegex("^https?://[A-Za-z0-9._~:/?#@!$&*+,;=%()-]{1,2000}$")]
    private static partial Regex DownloadUrlPattern();
}
