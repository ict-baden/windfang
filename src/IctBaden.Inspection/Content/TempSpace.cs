// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Content;

/// <summary>Sieht nur nach, was auf dem Datenträger noch frei ist. Für Aufrufer, die nichts Eigenes vorgeben.</summary>
/// <param name="folder">Ordner der Zwischendateien.</param>
/// <param name="reserve">So viel bleibt immer frei.</param>
internal sealed class FolderSpace(string folder, long reserve = 1L << 30) : ITempSpace
{
    public ValueTask<SpaceAnswer> TakeAsync(long bytes, CancellationToken ct)
    {
        try
        {
            return ValueTask.FromResult(new DriveInfo(folder).AvailableFreeSpace - bytes >= reserve ? SpaceAnswer.Granted : SpaceAnswer.Busy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Netzlaufwerke nennen ihn manchmal nicht; dann meldet sich erst das volle Laufwerk
            return ValueTask.FromResult(SpaceAnswer.Granted);
        }
    }

    public void Return(long bytes) { }

    public void Dispose() { }
}

/// <summary>Für die entpackten Daten ist auf dem Datenträger kein Platz.</summary>
/// <param name="forGood">Auch später nicht.</param>
internal sealed class SpaceRefusedException(bool forGood) : IOException("Für entpackte Daten ist zu wenig Platz.")
{
    public bool ForGood => forGood;
}
