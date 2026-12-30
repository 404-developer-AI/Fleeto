using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Fleeto.Core.Domain;

namespace Fleeto.Infrastructure.Security;

/// <summary>What one fetch of a blocklist gave: the networks Fleeto may block, and how many lines it left out.</summary>
public sealed record IpFeedParse(IReadOnlyList<string> Networks, int Skipped);

/// <summary>
/// Reads a blocklist (0.7.0, security monitor step 3) into canonical CIDR networks. Leaves out what may never be blocked, whatever
/// a list says: private and reserved ranges (FireHOL level1 lists 10.0.0.0/8 and 172.16.0.0/12, where the containers of the
/// instance live) and networks wider than /8 or /19. Unreadable lines are counted, never fatal: one bad line does not cost the list.
/// </summary>
public static class IpFeedParser
{
    public static IpFeedParse Parse(IpFeedFormat format, string text) => Parse(format, [new StringReader(text)]);

    /// <summary>
    /// Reads the parts of a list line by line, so what it takes in memory follows from the networks it holds and not from the number of lines.
    /// </summary>
    /// <exception cref="InvalidDataException">The list has more than <see cref="IpFeeds.MaxLines"/> lines.</exception>
    public static IpFeedParse Parse(IpFeedFormat format, IEnumerable<TextReader> parts)
    {
        var networks = new HashSet<string>(StringComparer.Ordinal);
        var skipped = 0;
        var lines = 0;
        foreach (var raw in parts.SelectMany(Lines))
        {
            if (++lines > IpFeeds.MaxLines)
            {
                throw new InvalidDataException($"The list has more than {IpFeeds.MaxLines:N0} lines, which looks like a broken download. The previous list stays in use.");
            }

            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';')
            {
                continue;
            }

            var candidate = format == IpFeedFormat.JsonLinesCidr ? Cidr(line) : Token(line);
            if (candidate is null)
            {
                // A metadata line of a JSON list is not an unreadable line.
                if (format == IpFeedFormat.PlainList)
                {
                    skipped++;
                }

                continue;
            }

            if (!IpNetworks.TryParse(candidate, out var network) || IpNetworks.TouchesReserved(network) || IpNetworks.IsTooWide(network))
            {
                skipped++;
                continue;
            }

            networks.Add(IpNetworks.Format(network));
        }

        return new IpFeedParse([.. networks], skipped);
    }

    private static IEnumerable<string> Lines(TextReader reader)
    {
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    /// <summary>The first word of a line, without a trailing comment.</summary>
    private static string? Token(string line)
    {
        var end = line.IndexOfAny([' ', '\t', '#', ';', ',']);
        var token = end < 0 ? line : line[..end];
        return token.Length == 0 ? null : token;
    }

    private static string? Cidr(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("cidr", out var cidr) && cidr.ValueKind == JsonValueKind.String
                ? cidr.GetString()
                : null;
        }
        // Half a character in an escape is valid JSON, and reading the string then fails with InvalidOperationException.
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Why the networks of a new list must not replace the ones before, or null when they may: refused by their number, or because together
    /// they cover more addresses than a list of attackers can hold, however few networks that takes.
    /// </summary>
    public static string? Refusal(int previous, IReadOnlyList<string> next)
    {
        if (Refusal(previous, next.Count) is { } refusal)
        {
            return refusal;
        }

        var (ipv4, ipv6) = Coverage(next);
        if (ipv4 > IpFeeds.MaxIPv4Share * Math.Pow(2, 32))
        {
            return $"The list covers {(ipv4 / Math.Pow(2, 32) * 100).ToString("0.#", CultureInfo.InvariantCulture)}% of all IPv4 addresses, more than the " +
                   $"{IpFeeds.MaxIPv4Share * 100:0}% Fleeto accepts, and would shut out ordinary callers. The previous list stays in use; Fleeto tries again later.";
        }

        return ipv6 > Math.Pow(2, 128 - IpFeeds.MaxIPv6Prefix)
            ? "The list covers more IPv6 addresses than Fleeto accepts and would shut out ordinary callers. The previous list stays in use; Fleeto tries again later."
            : null;
    }

    /// <summary>How many IPv4 and IPv6 addresses the networks cover together; one inside another counts once.</summary>
    internal static (double IPv4, double IPv6) Coverage(IEnumerable<string> networks)
    {
        var parsed = networks.Select(n => IpNetworks.TryParse(n, out var network) ? network : (IPNetwork?)null).OfType<IPNetwork>()
            .ToLookup(n => n.BaseAddress.AddressFamily, IpNetworks.Range);
        return (Sum(parsed[AddressFamily.InterNetwork]), Sum(parsed[AddressFamily.InterNetworkV6]));

        static double Sum(IEnumerable<(UInt128 First, UInt128 Last)> ranges)
        {
            // Two networks are apart or one holds the other, so a range that starts inside the one before adds nothing.
            var total = 0d;
            UInt128? covered = null;
            foreach (var (first, last) in ranges.OrderBy(r => r.First).ThenByDescending(r => r.Last))
            {
                if (covered is { } end && first <= end)
                {
                    continue;
                }

                total += (double)(last - first) + 1;
                covered = last;
            }

            return total;
        }
    }

    /// <summary>
    /// Why a new list must not replace the one before by its number of networks, or null when it may: too large, or shrunk to less than half of a list that
    /// held at least <see cref="IpFeeds.ShrinkFloor"/> networks, which means the source is broken rather than the internet cleaner.
    /// </summary>
    public static string? Refusal(int previous, int next)
    {
        if (next > IpFeeds.MaxEntries)
        {
            return $"The list holds {next:N0} networks, more than the {IpFeeds.MaxEntries:N0} Fleeto accepts. The previous list stays in use.";
        }

        return previous >= IpFeeds.ShrinkFloor && next < previous * IpFeeds.MinShare
            ? $"The list shrank from {previous:N0} to {next:N0} networks, which looks like a broken download. The previous list stays in use; Fleeto tries again later."
            : null;
    }
}
