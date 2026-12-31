// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Diagnostics;
using Windfang.Core.Data;

namespace Windfang.Core;

/// <summary>
/// Besitz im Datenordner unter Linux. Der Dienst läuft unter einem eigenen Konto; an seinen Ordner kommt sonst nur root. Was ein Befehl mit sudo dort anlegt,
/// gehört root, und der Dienst könnte es nicht lesen: Nach einer zurückgespielten Sicherung startete er nicht mehr. .NET kennt keinen Besitzer, deshalb stat, find und chown.
/// </summary>
internal static class UnixOwner
{
    private const string Root = "0";

    /// <summary>Gibt dem Besitzer des Ordners, was darin root gehört. Ohne root-Rechte oder in einem Ordner von root geschieht nichts.</summary>
    public static void GiveBack(string folder)
    {
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess || !Directory.Exists(folder)) return;
        if (Output("stat", "-Lc", "%u", folder) is { } owner && owner != Root) GiveInside(folder, $"--reference={Inside(folder)}");
    }

    /// <summary>
    /// Richtet den Ordner für ein Konto ein, das mit <c>--user</c> genannt ist: legt ihn an, wenn er fehlt, und gibt ihn dem Konto, solange er root gehört.
    /// Gehört er schon jemandem, bekommt dieser nur zurück, was darin root gehört.
    /// </summary>
    /// <exception cref="ConfigurationException">Der Ordner enthält fremde Dateien.</exception>
    public static void Prepare(string folder, string user)
    {
        if (!Directory.Exists(folder)) _ = new DataFolder(folder);
        if (Output("stat", "-Lc", "%u", folder) == Root)
        {
            var data = new DataFolder(folder);
            var foreign = Directory.EnumerateFileSystemEntries(data.Root).Any(e => e != data.Logs && e != data.Temp);
            if (foreign && !FolderGuard.HasOwnEntries(folder))
            {
                throw new ConfigurationException($"Der Ordner {folder} enthält fremde Dateien und gehört root. Bitte einen eigenen, leeren Ordner angeben oder ihn vorher selbst dem Konto „{user}“ geben (chown).");
            }
            Output("chown", $"{user}:", "--", Inside(folder));
        }
        GiveBack(folder);
    }

    /// <summary>Das Konto gibt es auf diesem Rechner.</summary>
    public static bool Exists(string user) => user.Length > 0 && user[0] != '-' && Output("id", "-u", user) is { Length: > 0 };

    /// <summary>Verweisen folgt das nicht, und Dateien mit mehreren Namen bleiben, wie sie sind: Sonst könnte das Konto des Dienstes root eine fremde Datei unterschieben.</summary>
    private static void GiveInside(string folder, string owner) =>
        Output("find", Inside(folder), "-user", Root, "(", "-type", "d", "-o", "-type", "f", "-links", "1", ")", "-exec", "chown", "-h", owner, "--", "{}", "+");

    /// <summary>Mit Schrägstrich am Ende: Den Ordner eines dynamischen Kontos zeigt systemd über einen Verweis.</summary>
    private static string Inside(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + "/";

    /// <summary>Ausgabe eines Programms; <c>null</c>, wenn es das nicht gibt oder es scheitert.</summary>
    private static string? Output(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null) return null;
            process.ErrorDataReceived += static (_, _) => { }; // sonst bliebe ein Programm mit vielen Meldungen stehen
            process.BeginErrorReadLine();
            var text = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit();
            return process.ExitCode == 0 ? text : null;
        }
        catch (Win32Exception)
        {
            return null; // ohne diese Programme läuft hier auch kein eigenes Dienstkonto
        }
    }
}
