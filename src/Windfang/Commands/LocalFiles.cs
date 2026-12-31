// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Commands;

/// <summary>Namen, die von außen kommen und hier zu Dateien oder Ordnern werden sollen.</summary>
internal static class LocalName
{
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$", "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>
    /// Der Name taugt auf jedem System als einfacher Dateiname, ohne Pfad, Datenstrom, Gerät oder Steuerzeichen. Der Server hat das schon geprüft; hier noch einmal, weil der Befehl sonst
    /// jemandem vertrauen müsste, der sich für den Server ausgibt. Mit Punkt am Anfang bliebe die Datei unter Linux unsichtbar.
    /// </summary>
    public static bool IsUsable(string name) =>
        name.Length is > 0 and <= 255 && System.Text.Encoding.UTF8.GetByteCount(name) <= 255 && name[0] is not ('.' or ' ') && name[^1] is not ('.' or ' ')
        && !name.Any(c => c < ' ' || c == '\u007f' || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format || "<>:\"/\\|?*".Contains(c, StringComparison.Ordinal))
        && !Reserved.Contains(name.Split('.', 2)[0].TrimEnd(' '));
}

/// <summary>
/// Reihe an einem Ordner: Startet der Zeitplan einen Befehl, während der vorige Lauf noch überträgt, wartet der neue nicht, sondern geht. Die Sperre ist eine versteckte Datei, die das
/// Betriebssystem auch nach einem Absturz freigibt.
/// </summary>
internal sealed class FolderTurn : IDisposable
{
    private readonly FileStream _file;

    private FolderTurn(FileStream file) => _file = file;

    /// <summary>Nimmt sich die Reihe; <c>null</c>, wenn ein anderer dran ist.</summary>
    /// <exception cref="ConfigurationException">In den Ordner lässt sich nicht schreiben.</exception>
    public static FolderTurn? Take(string folder, string command)
    {
        var path = Path.Combine(folder, $".windfang-{command}.lock");
        if (new FileInfo(path).LinkTarget is not null) throw new ConfigurationException($"{path} ist ein Verweis und gehört nicht dorthin.");
        try
        {
            // Unter Windows verschwindet sie danach wieder. Unter Linux könnte ein zweiter Lauf sie öffnen, während sie gelöscht wird, und beide hielten sich für den einzigen.
            return new FolderTurn(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None));
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigurationException($"In den Ordner {folder} lässt sich nicht schreiben.");
        }
        catch (IOException) when (File.Exists(path))
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _file.Dispose();
}

/// <summary>Kennzeichen „aus dem Internet“ unter Windows: Explorer, SmartScreen und Office behandeln die Datei dann vorsichtiger.</summary>
internal static class DownloadMark
{
    /// <summary>Setzt es. Auf Datenträgern ohne NTFS geht das nicht; dann bleibt die Datei ohne.</summary>
    /// <returns><c>false</c>, wenn es nicht ging.</returns>
    public static bool Set(string path)
    {
        if (!OperatingSystem.IsWindows()) return true;
        try
        {
            File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}
