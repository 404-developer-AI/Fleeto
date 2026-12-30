using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Fleeto.StatusPages;

/// <summary>
/// Judges a message as a whole: the first thing that is wrong refuses all of it. The reason names the rule and never repeats a value, because
/// it ends up in a log and the address of a page is a secret.
/// </summary>
public static partial class StatusMessageRules
{
    /// <summary>The last part of a client page: a readable name and 26 characters of base32, which is 130 bits.</summary>
    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,38}[a-z0-9])?-[a-z2-7]{26}\z")]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"\A(?=.{1,253}\z)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z")]
    private static partial Regex HostPattern();

    [GeneratedRegex(@"\A#[0-9a-fA-F]{6}\z")]
    private static partial Regex ColorPattern();

    [GeneratedRegex(@"\A[0-9a-f]{64}\z")]
    private static partial Regex HashPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_+-]{1,40}(?:/[A-Za-z0-9_+-]{1,40}){0,2}\z")]
    private static partial Regex TimeZonePattern();

    /// <summary>
    /// Null when the message may take effect on the status host with the name <paramref name="fqdn"/>. The signature has been verified before this.
    /// </summary>
    public static string? Refuse(StatusMessage message, Guid instanceId, string fqdn, IReadOnlySet<string> domains, DateTime? lastAccepted, DateTime now)
    {
        if (message.Format != StatusProtocol.Format)
        {
            return "The format is not supported.";
        }

        if (message.InstanceId != instanceId)
        {
            return "The message is of another instance.";
        }

        // Every status host of an instance knows the same key, so without this one could pass a message on to the next.
        if (message.Recipient is { } recipient && !string.Equals(recipient, fqdn, StringComparison.OrdinalIgnoreCase))
        {
            return "The message is for another status host.";
        }

        if (message.SentAt.Kind != DateTimeKind.Utc)
        {
            return "The send time is not in UTC.";
        }

        if (lastAccepted is { } last && message.SentAt <= last)
        {
            return "The message is not newer than the last one.";
        }

        if ((message.SentAt - now).Duration() > StatusProtocol.MaxClockDifference)
        {
            return "The send time differs too much from the clock of the status host.";
        }

        return message.Kind switch
        {
            StatusMessageKind.Snapshot => RefuseSnapshot(message, domains),
            StatusMessageKind.Withdrawn => RefuseSnapshot(message, domains)
                ?? (message.Pages.Any(p => p.Content is not null) ? "A withdrawal holds the content of a page." : null),
            StatusMessageKind.KeyChanged => IsPublicKey(message.NextPublicKey) ? null : "The next public key is not valid.",
            _ => null,
        };
    }

    private static string? RefuseSnapshot(StatusMessage message, IReadOnlySet<string> domains)
    {
        if (message.Pages.Count > StatusProtocol.MaxPages || message.Targets.Count > StatusProtocol.MaxTargets)
        {
            return "The message holds too many pages or targets.";
        }

        if (message.StoredMeasurement < 0)
        {
            return "The last stored measurement is not valid.";
        }

        var ids = new HashSet<Guid>();
        var addresses = new HashSet<(string, string)>();
        foreach (var page in message.Pages)
        {
            if (page is null || !ids.Add(page.Id))
            {
                return "A page is missing or listed twice.";
            }

            if (!domains.Contains(page.Host))
            {
                return "A page is under a domain this instance may not use.";
            }

            if (page.Path.Length > 0 && !PathPattern().IsMatch(page.Path))
            {
                return "The address of a page is not valid.";
            }

            if (!addresses.Add((page.Host, page.Path)))
            {
                return "Two pages have the same address.";
            }

            if (!HashPattern().IsMatch(page.Hash))
            {
                return "The hash of a page is not valid.";
            }

            if (page.Content is { } content && RefusePackedContent(content, page.Hash) is { } reason)
            {
                return reason;
            }
        }

        ids.Clear();
        foreach (var target in message.Targets)
        {
            if (target is null || !ids.Add(target.Id))
            {
                return "A target is missing or listed twice.";
            }

            if (!IsTarget(target))
            {
                return "A target is not valid.";
            }
        }

        return null;
    }

    private static string? RefusePackedContent(string content, string hash)
    {
        if (content.Length > StatusProtocol.MaxContentCharacters)
        {
            return "The content of a page is too large.";
        }

        if (StatusProtocol.HashOf(content) != hash)
        {
            return "The content of a page does not match its hash.";
        }

        return StatusProtocol.Deserialize<PageContent>(Encoding.UTF8.GetBytes(content)) is { } parsed
            ? RefuseContent(parsed)
            : "The content of a page cannot be read.";
    }

    /// <summary>Null when the content can be shown. Web uses the same rules before it stores what a user writes.</summary>
    public static string? RefuseContent(PageContent content)
    {
        if (!IsLine(content.Title, StatusProtocol.MaxTitle) || !IsLine(content.Look.Name, StatusProtocol.MaxName))
        {
            return "The title or the name on a page is not valid.";
        }

        if (!IsTimeZoneName(content.TimeZone))
        {
            return "The time zone of a page is not known.";
        }

        if (!ColorPattern().IsMatch(content.Look.Accent))
        {
            return "The accent color is not valid.";
        }

        if (content.Look.Logo is { } logo && LogoType(logo) is null)
        {
            return "The logo is not a PNG or JPEG image, or it is too large.";
        }

        if (content.Components.Count > StatusProtocol.MaxComponents || content.Events.Count > StatusProtocol.MaxEvents)
        {
            return "A page holds too many components or events.";
        }

        var ids = new HashSet<Guid>();
        foreach (var component in content.Components)
        {
            if (component is null || !ids.Add(component.Id) || !IsLine(component.Name, StatusProtocol.MaxName)
                || component.UptimePercent is < 0 or > 100 || component.LastMeasuredAt is { Kind: not DateTimeKind.Utc } || !AreDays(component.Days))
            {
                return "A component is not valid.";
            }
        }

        if (content.Layout is { } layout && PageLayoutRules.Refuse(layout) is { } problem)
        {
            return problem;
        }

        ids.Clear();
        foreach (var item in content.Events)
        {
            if (item is null || !ids.Add(item.Id) || !IsLine(item.Title, StatusProtocol.MaxTitle)
                || item.StartsAt.Kind != DateTimeKind.Utc || item.EndsAt is { Kind: not DateTimeKind.Utc } || item.EndsAt < item.StartsAt
                || item.Texts.Count > StatusProtocol.MaxTextsPerEvent
                || item.Texts.Any(text => text is null || text.At.Kind != DateTimeKind.Utc || !IsText(text.Text)))
            {
                return "An incident or maintenance is not valid.";
            }
        }

        return null;
    }

    /// <summary>The shape of a target only. Whether its address may be measured is judged on the address it really connects to.</summary>
    public static bool IsTarget(MeasuringTarget target)
    {
        if (target.Address.Length is 0 or > 2000 || target.Address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            return false;
        }

        return target.Kind switch
        {
            TargetKind.Http => target.Port is null && Uri.TryCreate(target.Address, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) && uri.UserInfo.Length == 0 && uri.Host.Length > 0,
            TargetKind.Tcp => target.Port is >= 1 and <= 65535 && IsHostOrAddress(target.Address),
            TargetKind.Ping => target.Port is null && IsHostOrAddress(target.Address),
            _ => false,
        };
    }

    /// <summary>
    /// The name of a time zone this computer knows, as Europe/Brussels. The shape is judged first: on Linux the name is the path of a file, so a
    /// name that leads elsewhere would read that file.
    /// </summary>
    public static bool IsTimeZoneName(string name) => TimeZonePattern().IsMatch(name) && TimeZoneInfo.TryFindSystemTimeZoneById(name, out _);

    /// <summary>One line of plain text: no control characters and not only spaces.</summary>
    public static bool IsLine(string text, int max) =>
        text.Length <= max && !string.IsNullOrWhiteSpace(text) && !text.Any(IsForbidden);

    /// <summary>Plain text in which a line break is allowed.</summary>
    public static bool IsText(string text) =>
        text.Length <= StatusProtocol.MaxText && !string.IsNullOrWhiteSpace(text) && !text.Any(c => c != '\n' && IsForbidden(c));

    /// <summary>The media type of a logo judged by its first bytes, or null when it is not a logo.</summary>
    public static string? LogoType(string base64)
    {
        if (base64.Length > (StatusProtocol.MaxLogoBytes / 3 * 4) + 8)
        {
            return null;
        }

        var bytes = new byte[base64.Length];
        if (!Convert.TryFromBase64String(base64, bytes, out var length) || length > StatusProtocol.MaxLogoBytes)
        {
            return null;
        }

        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        byte[] jpeg = [0xFF, 0xD8, 0xFF];
        var image = bytes.AsSpan(0, length);
        return image.StartsWith(png) ? "image/png" : image.StartsWith(jpeg) ? "image/jpeg" : null;
    }

    private static bool IsHostOrAddress(string value) =>
        IPAddress.TryParse(value, out _) || HostPattern().IsMatch(value.ToLower(CultureInfo.InvariantCulture));

    private static bool IsPublicKey(string? base64)
    {
        var bytes = new byte[33];
        return base64 is { Length: 44 } && Convert.TryFromBase64String(base64, bytes, out var length) && length == 32;
    }

    private static bool AreDays(IReadOnlyList<ComponentDay> days)
    {
        if (days.Count > StatusProtocol.MaxDays)
        {
            return false;
        }

        // A day in which the clock goes back has 25 hours.
        const int longest = 25 * 3600;
        for (var i = 0; i < days.Count; i++)
        {
            var day = days[i];
            if (day is null || day.Working is < 0 or > longest || day.Degraded is < 0 or > longest || day.Down is < 0 or > longest
                || day.Maintenance is < 0 or > longest || day.Working + day.Degraded + day.Down + day.Maintenance > longest
                || (i > 0 && day.Day <= days[i - 1].Day))
            {
                return false;
            }
        }

        return true;
    }

    // Format characters include the marks that reverse the direction of text, which can make a line read differently.
    private static bool IsForbidden(char c) =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;
}
