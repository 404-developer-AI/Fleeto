using Fleeto.Core.Entities;

namespace Fleeto.Core.Domain;

/// <summary>
/// How many targets a check has on one endpoint. The target of a result is the word of the agent, so check evaluation keeps no more of them
/// than a check can have: one state for a check of one thing (a host, a service, the CPU), and at most <see cref="Maximum"/> for a check
/// that lists what it finds (every drive, disk, array or certificate).
/// </summary>
public static class CheckTargets
{
    /// <summary>The most targets one check keeps on one endpoint.</summary>
    public const int Maximum = 100;

    /// <summary>At the maximum, a target without results for this long, and for three intervals, makes room for a new one.</summary>
    public static readonly TimeSpan GoneAfter = TimeSpan.FromDays(2);

    /// <summary>True when the check reports on one thing. A new check type that lists what it finds is added here.</summary>
    public static bool HasOne(CheckType type, IReadOnlyDictionary<string, string> parameters) => type switch
    {
        CheckType.CertificateExpiry => false,
        CheckType.DiskFree or CheckType.FolderGrowth => !IsAll(type, parameters, "drive"),
        CheckType.RaidState => !IsAll(type, parameters, "array"),
        CheckType.DiskHealth or CheckType.DiskTemperature => !IsAll(type, parameters, "disk"),
        _ => true
    };

    /// <summary>True when <paramref name="target"/> is what the parameters of a check of one thing name; empty for one that names nothing.</summary>
    public static bool IsNamed(CheckType type, IReadOnlyDictionary<string, string> parameters, string target)
    {
        var named = type switch
        {
            CheckType.DiskFree or CheckType.FolderGrowth => Value(type, parameters, "drive"),
            CheckType.RaidState => Value(type, parameters, "array"),
            CheckType.DiskHealth or CheckType.DiskTemperature => Value(type, parameters, "disk"),
            CheckType.ServiceRunning => Value(type, parameters, "service"),
            CheckType.ProcessRunning => Value(type, parameters, "process"),
            CheckType.File => Value(type, parameters, "path"),
            CheckType.VirtualMachine => Value(type, parameters, "vm"),
            CheckType.Ping => Value(type, parameters, "host"),
            CheckType.TcpPort => HostAndPort(Value(type, parameters, "host").Trim('[', ']'), Value(type, parameters, "port")),
            _ => string.Empty
        };
        return string.Equals(Normalize(named), Normalize(target), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The results of an HTTP(S) check have a second, fixed target: the certificate of the site.</summary>
    public static bool IsSecondary(CheckType type, string target) => type == CheckType.Http && target == CheckEvaluator.CertificateTarget;

    private static bool IsAll(CheckType type, IReadOnlyDictionary<string, string> parameters, string name) => Value(type, parameters, name) == "*";

    private static string Value(CheckType type, IReadOnlyDictionary<string, string> parameters, string name) =>
        CheckCatalog.ParameterOrDefault(type, parameters, name).Trim();

    // As the agent writes it: an IPv6 address between brackets.
    private static string HostAndPort(string host, string port) => host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";

    // "C:\" and "C:" are one drive, and the gateway keeps at most 256 characters of a target.
    private static string Normalize(string value) => SafeText.Cut(value.Length > 1 ? value.TrimEnd('\\', '/') : value, 256);
}
