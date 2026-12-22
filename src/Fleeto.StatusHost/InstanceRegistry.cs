using System.Text.Json;

namespace Fleeto.StatusHost;

public sealed class StatusHostOptions
{
    /// <summary>The name of the status host itself. Messages are accepted under this name only.</summary>
    public string Fqdn { get; set; } = string.Empty;

    /// <summary>One file per linked instance, written by the installer. Read only.</summary>
    public string InstancesPath { get; set; } = "/etc/status-host/instances";

    public string DataPath { get; set; } = "/var/lib/status-host";

    /// <summary>The proxy in front, the only one whose X-Forwarded-For counts.</summary>
    public string TrustedProxy { get; set; } = string.Empty;

    /// <summary>The public addresses of this VPS, which it never measures.</summary>
    public string[] OwnAddresses { get; set; } = [];
}

/// <summary>The linked instances. Read at start: linking or removing one restarts the service.</summary>
public sealed class InstanceRegistry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly Dictionary<Guid, HostedInstance> _byId = [];
    private readonly Dictionary<string, HostedInstance> _byDomain = new(StringComparer.Ordinal);

    public InstanceRegistry(StatusHostOptions options, TimeProvider time)
    {
        if (!Directory.Exists(options.InstancesPath))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(options.InstancesPath, "*.json").Order(StringComparer.Ordinal))
        {
            var linked = JsonSerializer.Deserialize<LinkedInstance>(File.ReadAllBytes(file), Json)
                ?? throw new InvalidOperationException($"{Path.GetFileName(file)} is empty.");
            if (Convert.FromBase64String(linked.PublicKey).Length != 32 || linked.Domains.Count == 0)
            {
                throw new InvalidOperationException($"{Path.GetFileName(file)} has no valid public key or no domain.");
            }

            var folder = Path.Combine(options.DataPath, linked.InstanceId.ToString("N"));
            var instance = new HostedInstance(linked, options.Fqdn, new InstanceFiles(folder), time);
            _byId.Add(linked.InstanceId, instance);
            foreach (var domain in linked.Domains)
            {
                // Two instances never share a domain: one could then show a page in the name of the other.
                if (domain == options.Fqdn || !_byDomain.TryAdd(domain, instance))
                {
                    throw new InvalidOperationException($"The domain {domain} is in use already.");
                }
            }
        }
    }

    public IReadOnlyCollection<HostedInstance> All => _byId.Values;

    public HostedInstance? ById(Guid id) => _byId.GetValueOrDefault(id);

    public HostedInstance? ByDomain(string host) => _byDomain.GetValueOrDefault(host);
}
