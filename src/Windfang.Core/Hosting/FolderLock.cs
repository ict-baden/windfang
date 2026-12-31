// SPDX-License-Identifier: MIT
using Windfang.Core;

namespace Windfang.Hosting;

/// <summary>Merkt, dass ein Prozess den Datenordner benutzt. Das Betriebssystem gibt die Sperre auch nach einem Absturz frei.</summary>
internal sealed class FolderLock : IDisposable
{
    private readonly FileStream _file;

    private FolderLock(FileStream file) => _file = file;

    /// <summary>Nimmt die Sperre oder liefert <c>null</c>, wenn ein anderer Prozess sie hat.</summary>
    public static FolderLock? TryTake(DataFolder folder, string file = "windfang.lock")
    {
        try
        {
            folder.CreatePrivateIfMissing(file);
            return new FolderLock(new FileStream(folder.Path(file), FileMode.Open, FileAccess.ReadWrite, FileShare.None));
        }
        catch (IOException)
        {
            return null;
        }
    }

    public void Dispose() => _file.Dispose();
}
