using System.Text.Encodings.Web;
using System.Text.Json;
using Fleeto.StatusPages;

namespace Fleeto.StatusHost;

/// <summary>What the installer wrote for an instance: the only configuration besides the name of the status host.</summary>
public sealed record LinkedInstance
{
    public required Guid InstanceId { get; init; }

    /// <summary>ed25519, base64.</summary>
    public required string PublicKey { get; init; }

    public required IReadOnlyList<string> Domains { get; init; }
}

public sealed record StoredPage(Guid Id, string Host, string Path, string Hash, string Content);

/// <summary>Everything kept of one instance except its measurements. Written as a whole, so it is never half of one message.</summary>
public sealed record InstanceData
{
    /// <summary>The send time of the last message that was accepted; an older or equal one is a replay.</summary>
    public DateTime? LastAccepted { get; init; }

    public DateTime? LastSnapshot { get; init; }
    public DateTime? UpdateStarted { get; init; }
    public DateTime? UpdateEnded { get; init; }

    /// <summary>A key announced with the current one. It holds only while the configured key is the one it replaced.</summary>
    public string? NextPublicKey { get; init; }

    public string? ReplacedPublicKey { get; init; }
    public IReadOnlyList<StoredPage> Pages { get; init; } = [];
    public IReadOnlyList<MeasuringTarget> Targets { get; init; } = [];
}

/// <summary>Files of one instance in a folder of its own.</summary>
public sealed class InstanceFiles(string folder)
{
    // Read by this service only, so quotes in the content of a page do not have to take six characters.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _data = Path.Combine(folder, "state.json");
    private readonly string _measurements = Path.Combine(folder, "measurements.jsonl");

    /// <summary>Throws when the file cannot be read, is not valid or is larger than <paramref name="maxBytes"/>.</summary>
    public InstanceData LoadData(long maxBytes)
    {
        if (!File.Exists(_data))
        {
            return new InstanceData();
        }

        using var stream = File.OpenRead(_data);
        return stream.Length > maxBytes ? throw new InvalidDataException("The file is larger than the room of the instance.")
            : JsonSerializer.Deserialize<InstanceData>(stream, Json) ?? new InstanceData();
    }

    /// <summary>On the disk before it returns: a replay must be refused after a power cut too.</summary>
    public void SaveData(InstanceData data) => Replace(_data, stream => JsonSerializer.Serialize(stream, data, Json));

    /// <summary>The newest ones, at most <paramref name="maximum"/>.</summary>
    public List<Measurement> LoadMeasurements(int maximum)
    {
        var result = new List<Measurement>();
        if (!File.Exists(_measurements))
        {
            return result;
        }

        foreach (var line in File.ReadLines(_measurements))
        {
            try
            {
                if (JsonSerializer.Deserialize<Measurement>(line, Json) is { } measurement)
                {
                    result.Add(measurement);
                    if (result.Count >= 2L * maximum)
                    {
                        result.RemoveRange(0, result.Count - maximum);
                    }
                }
            }
            catch (JsonException)
            {
                // The last line after a power cut. A measurement that is lost is a minute that was not measured.
            }
        }

        result.RemoveRange(0, Math.Max(0, result.Count - maximum));
        return result;
    }

    public void AppendMeasurements(IEnumerable<Measurement> measurements)
    {
        Directory.CreateDirectory(folder);
        File.AppendAllLines(_measurements, measurements.Select(m => JsonSerializer.Serialize(m, Json)));
    }

    public void ReplaceMeasurements(IReadOnlyCollection<Measurement> measurements) => Replace(_measurements, stream =>
    {
        using var writer = new StreamWriter(stream, leaveOpen: true);
        foreach (var measurement in measurements)
        {
            writer.WriteLine(JsonSerializer.Serialize(measurement, Json));
        }
    });

    private void Replace(string path, Action<Stream> write)
    {
        Directory.CreateDirectory(folder);
        var temporary = path + ".new";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            write(stream);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
