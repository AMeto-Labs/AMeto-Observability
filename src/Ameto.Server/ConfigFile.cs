namespace Ameto.Server;

/// <summary>Where the server finds its <c>config.yml</c>.</summary>
internal static class ConfigFile
{
    private const string Name = "config.yml";

    /// <summary>
    /// Beside the server, or beside the program that started it. They are two places in an install of
    /// <c>setup.exe</c> alone: <c>Ameto.Server.exe</c> and <c>config.yml</c> stand in the folder of the install, and the
    /// server in one of two below it, which change places at an upgrade (<c>install/windows/ameto.iss</c>).
    /// </summary>
    /// <param name="server">The folder of the server's own files.</param>
    /// <param name="program">The executable of this process, where it is known.</param>
    public static string Locate(string server, string? program)
    {
        string beside = Path.Combine(server, Name);
        if (File.Exists(beside) || Path.GetDirectoryName(program) is not { Length: > 0 } folder) return beside;

        string above = Path.Combine(folder, Name);
        return File.Exists(above) ? above : beside;   // with neither, the error names the usual place
    }
}
