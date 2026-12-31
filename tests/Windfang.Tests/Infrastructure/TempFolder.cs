// SPDX-License-Identifier: MIT
namespace Windfang.Tests;

/// <summary>Eigener Ordner in Temp, der am Ende verschwindet.</summary>
public sealed class TempFolder : IDisposable
{
    public TempFolder()
    {
        // unter Linux nur für das eigene Konto, wie es ein Datenordner mit vorab abgelegten Dateien verlangt; unter Windows ist Temp schon so
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Path);
        else Directory.CreateDirectory(Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Pfad.</summary>
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "windfang-tests", Guid.NewGuid().ToString("N"));

    /// <summary>Pfad einer Datei darin.</summary>
    public string File(string name) => System.IO.Path.Combine(Path, name);

    /// <inheritdoc/>
    public void Dispose()
    {
        for (var i = 0; ; i++)
        {
            try
            {
                Directory.Delete(Path, recursive: true);
                return;
            }
            catch (IOException) when (i < 50)
            {
                Thread.Sleep(100); // ein beendeter Prozess gibt seine Dateien unter Windows verzögert frei
            }
        }
    }
}
