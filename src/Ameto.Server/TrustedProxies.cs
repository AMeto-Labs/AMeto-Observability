using System.Net;

namespace Ameto.Server;

/// <summary>
/// <c>Ameto:KnownProxies</c>, sorted into what the forwarded-headers middleware takes and what it
/// cannot. The middleware reads two empty lists as "trust every source", so an entry that is not an
/// address has to be kept apart from no entry at all: dropping it would turn a list with a mistake
/// in it into no list.
/// </summary>
internal sealed class TrustedProxies
{
    public List<IPAddress> Addresses { get; } = [];
    public List<IPNetwork> Networks  { get; } = [];

    /// <summary>
    /// Entries that are neither an address nor a network, without the blanks around them; one with
    /// nothing in it by its place in the setting.
    /// </summary>
    public List<string>    Rejected  { get; } = [];

    /// <summary>
    /// Link-local addresses without a zone. A source has one (<c>fe80::1%3</c>), so such an entry is
    /// no source's address.
    /// </summary>
    public List<IPAddress> WithoutZone { get; } = [];

    /// <summary>Some entry can be used, so the middleware has something to check a source against.</summary>
    public bool HasUsableEntry => Addresses.Count > 0 || Networks.Count > 0;

    /// <summary>Nothing was configured: every source is trusted, with a warning at startup.</summary>
    public bool TrustsAnySource => !HasUsableEntry && Rejected.Count == 0;

    /// <summary>
    /// Reads the setting itself: no array is bound from it. The
    /// binder fills an array from the setting's items only, and skips an item it cannot make a string
    /// of, so <c>KnownProxies: 172.18.0.2</c>, <c>Ameto__KnownProxies=172.18.0.2</c> and
    /// <c>- ip: 172.18.0.2</c> would all bind to an empty array, which reads as no list. Here one value is
    /// its entries, separated by commas, and an item without a value is a wrong entry. A setting that
    /// is absent or blank is no list.
    /// </summary>
    public static TrustedProxies Read(IConfigurationSection setting)
    {
        var proxies = new TrustedProxies();
        if (!string.IsNullOrWhiteSpace(setting.Value))
            foreach (var entry in setting.Value.Split(','))
                proxies.Add(entry, setting.Key);
        foreach (var item in setting.GetChildren())
            proxies.Add(item.Value, $"{setting.Key}:{item.Key}");
        return proxies;
    }

    private void Add(string? entry, string place)
    {
        // Trimmed of more than the blank after a comma: a variables file with Windows line ends
        // leaves a carriage return at the end of the last entry.
        var value = entry?.Trim() ?? "";
        int slash = value.IndexOf('/');
        if (!IsWhole(slash < 0 ? value : value[..slash]))
            Rejected.Add(value.Length == 0 ? place : value);
        else if (slash < 0)
        {
            var address = IPAddress.Parse(value);
            // The middleware compares a source as IPv4 where it is one written as IPv6.
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            Addresses.Add(address);
            if (address is { IsIPv6LinkLocal: true, ScopeId: 0 }) WithoutZone.Add(address);
        }
        else if (IPNetwork.TryParse(value, out var network))
            Networks.Add(network.BaseAddress.IsIPv4MappedToIPv6 && network.PrefixLength >= 96
                ? new IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96)
                : network);
        else
            Rejected.Add(value);
    }

    /// <summary>
    /// Whether <paramref name="text"/> is an address written out. IPv4 has short forms, and .NET reads
    /// them as addresses nobody means: "10" as 0.0.0.10, "172.18" as 172.0.0.18, "010.0.0.5" as 8.0.0.5.
    /// </summary>
    private static bool IsWhole(string text) =>
        IPAddress.TryParse(text, out var address)
        && (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.ToString() == text);
}
