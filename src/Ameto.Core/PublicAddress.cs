namespace Ameto.Core;

/// <summary>The address people open Ameto at (<c>Ameto:PublicUrl</c>), which a link that the server sends out begins with.</summary>
public static class PublicAddress
{
    /// <summary>
    /// The address, without the slash at its end. Null when the setting is not one: that has to be whole, as a browser shows
    /// it, of http or https, with no query and no name or password in it.
    /// </summary>
    public static string? Read(string? setting) =>
        Uri.TryCreate(setting, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? uri.GetLeftPart(UriPartial.Path).TrimEnd('/')
            : null;
}
