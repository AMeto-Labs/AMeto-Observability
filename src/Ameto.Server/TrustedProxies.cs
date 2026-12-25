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

    /// <summary>Entries that are neither an address nor a network, without the blanks around them.</summary>
    public List<string>    Rejected  { get; } = [];

    /// <summary>Some entry can be used, so the middleware has something to check a source against.</summary>
    public bool HasUsableEntry => Addresses.Count > 0 || Networks.Count > 0;

    /// <summary>Nothing was configured: every source is trusted, with a warning at startup.</summary>
    public bool TrustsAnySource => !HasUsableEntry && Rejected.Count == 0;

    /// <summary>
    /// Reads the setting itself, not the <c>ServerOptions.KnownProxies</c> array bound from it. The
    /// binder fills an array from the setting's items only, and skips an item it cannot make a string
    /// of, so <c>KnownProxies: 172.18.0.2</c>, <c>Ameto__KnownProxies=172.18.0.2</c> and
    /// <c>- ip: 172.18.0.2</c> all bind to an empty array, which reads as no list. Here one value is
    /// its entries, separated by commas, and an item without a value is a wrong entry. A setting that
    /// is absent or blank is no list.
    /// </summary>
    public static TrustedProxies Read(IConfigurationSection setting)
    {
        var proxies = new TrustedProxies();
        if (!string.IsNullOrWhiteSpace(setting.Value))
            foreach (var entry in setting.Value.Split(','))
                proxies.Add(entry);
        foreach (var item in setting.GetChildren())
            proxies.Add(item.Value);
        return proxies;
    }

    private void Add(string? entry)
    {
        // Trimmed of more than the blank after a comma: a variables file with Windows line ends
        // leaves a carriage return at the end of the last entry.
        var value = entry?.Trim() ?? "";
        if (IPAddress.TryParse(value, out var address))
            Addresses.Add(address);
        else if (IPNetwork.TryParse(value, out var network))
            Networks.Add(network);
        else
            Rejected.Add(value);
    }
}
