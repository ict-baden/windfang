// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using System.Text;

namespace Windfang.Core.Operations;

/// <summary>Sagt, ob zwei Ordner sich denselben freien Platz teilen. Der Pfad verrät das nicht: Ein Nachbarordner liegt meist auf demselben Laufwerk, ein Unterordner kann ein eigenes sein.</summary>
internal static class Volumes
{
    /// <summary><c>null</c>, wenn es sich nicht feststellen lässt. Wer Platz vergibt, muss dann vom ungünstigen Fall ausgehen.</summary>
    public static bool? AreSame(string first, string second)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsVolume(Resolve(first)) is { } one && WindowsVolume(Resolve(second)) is { } two ? one.Equals(two, StringComparison.OrdinalIgnoreCase) : null;
            if (!OperatingSystem.IsLinux()) return null;
            var mounts = File.ReadAllLines("/proc/self/mountinfo");
            return AreSame(mounts, Resolve(first), Resolve(second));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Vergleicht nach der Liste der eingehängten Dateisysteme (<c>/proc/self/mountinfo</c>).</summary>
    internal static bool? AreSame(IReadOnlyList<string> mounts, string first, string second)
    {
        if (Find(mounts, first) is not { } one || Find(mounts, second) is not { } two) return null;
        if (one.Device == two.Device) return true;
        if (one.Kind != two.Kind) return false;
        // Teile eines Btrfs haben eigene Gerätenummern, aber denselben Platz; bei ZFS teilen ihn sich alle Dateisysteme eines Pools
        return one.Kind == "zfs" ? one.Source.Split('/')[0] == two.Source.Split('/')[0] : one.Source.Contains('/') && one.Source == two.Source;
    }

    private static (string Device, string Kind, string Source)? Find(IReadOnlyList<string> mounts, string path)
    {
        (string, string, string)? found = null;
        var longest = -1;
        foreach (var line in mounts)
        {
            // Nummer, Eltern, Gerät, Wurzel, Ort, Angaben …, „-“, Art, Quelle
            var fields = line.Split(' ');
            var rest = Array.IndexOf(fields, "-");
            if (rest < 6 || rest + 2 >= fields.Length) continue;
            var place = Plain(fields[4]);
            // Zweimal am selben Ort: Es gilt, was zuletzt kam
            if (place.Length < longest || !(place == "/" || path == place || path.StartsWith(place + "/", StringComparison.Ordinal))) continue;
            (longest, found) = (place.Length, (fields[2], fields[rest + 1], Plain(fields[rest + 2])));
        }
        return found;
    }

    /// <summary>Leerzeichen und Ähnliches stehen dort als „\040“.</summary>
    private static string Plain(string text)
    {
        if (!text.Contains('\\')) return text;
        var plain = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 3 < text.Length && text.AsSpan(i + 1, 3).IndexOfAnyExceptInRange('0', '7') < 0)
            {
                plain.Append((char)Convert.ToInt32(text.Substring(i + 1, 3), 8));
                i += 3;
            }
            else plain.Append(text[i]);
        }
        return plain.ToString();
    }

    /// <summary>Löst Verknüpfungen in jedem Teil des Pfads auf. Was es noch nicht gibt, liegt dort, wo sein Ordner liegt.</summary>
    private static string Resolve(string path)
    {
        path = Path.GetFullPath(path);
        var root = Path.GetPathRoot(path)!;
        var result = root;
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            result = Path.Combine(result, part);
            if (Path.Exists(result) && Directory.ResolveLinkTarget(result, true) is { } target) result = Resolve(target.FullName);
        }
        return result;
    }

    private static string? WindowsVolume(string path)
    {
        // Ein Laufwerk kann auch in einem Ordner eingehängt sein; der Buchstabe allein genügt nicht
        var place = new char[1024];
        var name = new char[64];
        if (!GetVolumePathNameW(path, place, place.Length) || !GetVolumeNameForVolumeMountPointW(Text(place), name, name.Length)) return null;
        return Text(name);

        static string Text(char[] buffer) => new(buffer, 0, Math.Max(0, Array.IndexOf(buffer, '\0')));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathNameW(string path, [Out] char[] volume, int length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, [Out] char[] name, int length);
}
