// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Content;

/// <summary>Sieht nur nach, was auf dem Datenträger noch frei ist. Für Aufrufer, die nichts Eigenes vorgeben.</summary>
/// <param name="folder">Ordner der Zwischendateien.</param>
/// <param name="reserve">So viel bleibt immer frei.</param>
internal sealed class FolderSpace(string folder, long reserve = 1L << 30) : ITempSpace
{
    public ValueTask<bool> TakeAsync(long bytes, CancellationToken ct)
    {
        try
        {
            return ValueTask.FromResult(new DriveInfo(folder).AvailableFreeSpace - bytes >= reserve);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Netzlaufwerke nennen ihn manchmal nicht; dann meldet sich erst das volle Laufwerk
            return ValueTask.FromResult(true);
        }
    }

    public void Return(long bytes) { }

    public void Dispose() { }
}

/// <summary>Für die entpackten Daten ist auf dem Datenträger kein Platz.</summary>
internal sealed class SpaceRefusedException() : IOException("Für entpackte Daten ist zu wenig Platz.");
