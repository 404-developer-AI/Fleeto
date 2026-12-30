namespace Fleeto.Core.Domain;

/// <summary>How long the security monitor keeps what it records (0.7.0).</summary>
public static class SecurityMonitorRules
{
    /// <summary>Signals of web and the gateway, per minute and address. The incidents and blocks made from them are kept longer.</summary>
    public static readonly TimeSpan SignalRetention = TimeSpan.FromDays(30);

    /// <summary>
    /// The most signals kept, oldest removed first, so an attack from many addresses never fills the disk. More than web and the gateway can
    /// write in three hours at their own limit, and detection reads one hour.
    /// </summary>
    public const int MaxSignals = 2_000_000;

    /// <summary>A block that ended by itself stays listed this long, then retention removes it.</summary>
    public static readonly TimeSpan EndedBlockRetention = TimeSpan.FromDays(30);

    /// <summary>A network a user has not signed in from for this long is forgotten (an IPv4 /24 of a person is personal data).</summary>
    public static readonly TimeSpan SignInNetworkRetention = TimeSpan.FromDays(400);
}
