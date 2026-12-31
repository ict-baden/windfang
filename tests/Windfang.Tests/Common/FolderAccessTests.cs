// SPDX-License-Identifier: MIT
using System.Security.AccessControl;
using System.Security.Principal;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Tests.Common;

/// <summary>Rechte und Besitzer des Datenordners.</summary>
public sealed class FolderAccessTests
{
    [Fact]
    public void A_folder_inside_the_private_folder_has_its_rights()
    {
        if (!OperatingSystem.IsWindows()) return; // sonst zählen Besitzer und Modus, nicht die Vererbung
        using var folder = new TempFolder();
        var data = Path.Combine(folder.Path, "daten");
        _ = new DataFolder(data);
        // Das Dienstkonto bekommt seinen Zugriff erst später und nur am Datenordner. In „logs“ kommt es nur, wenn der Ordner von dort erbt.
        Assert.True(new DirectoryInfo(data).GetAccessControl().AreAccessRulesProtected);
        Assert.False(new DirectoryInfo(Path.Combine(data, "logs")).GetAccessControl().AreAccessRulesProtected);
        Assert.True(FolderGuard.IsPrivate(Path.Combine(data, "logs")));
        // Eine Sicherung anderswo enthält jedes Geheimnis; dort zählt nicht, wer den Ordner darüber lesen darf.
        var outside = Path.Combine(folder.Path, "sicherung");
        new DataFolder(data).CreateFolder(outside);
        Assert.True(new DirectoryInfo(outside).GetAccessControl().AreAccessRulesProtected);
    }

    [Fact]
    public async Task A_folder_open_to_everyone_is_closed_before_anything_is_written()
    {
        using var folder = new TempFolder();
        Open(folder.Path);
        await using (var server = await WindfangFixture.StartAsync(configure: o => o with { DataFolder = Path.Combine(folder.Path, "daten") })) Assert.Empty(server.Get<DataFolder>().Access.Open);
        var data = Path.Combine(folder.Path, "daten2");
        Directory.CreateDirectory(data);
        Open(data);
        await using (var server = await WindfangFixture.StartAsync(configure: o => o with { DataFolder = data }))
        {
            Assert.NotEmpty(server.Get<DataFolder>().Access.Removed);
            Assert.False(IsOpen(data));
            foreach (var name in new[] { DatabaseOptions.SqliteFileName, DatabaseOptions.SqliteFileName + "-wal", MasterKey.FileName, "windfang.lock" }) Assert.False(IsOpen(Path.Combine(data, name)), name);
        }
    }

    [Fact]
    public void Files_opened_later_are_closed_again()
    {
        using var folder = new TempFolder();
        _ = new DataFolder(folder.Path);
        File.WriteAllText(folder.File(DatabaseOptions.SqliteFileName), "");
        Open(folder.File(DatabaseOptions.SqliteFileName));
        Open(folder.Path);
        Assert.NotEmpty(new DataFolder(folder.Path).Access.Removed);
        Assert.False(IsOpen(folder.Path));
        if (OperatingSystem.IsWindows()) Assert.False(IsOpen(folder.File(DatabaseOptions.SqliteFileName)));
        Assert.Empty(new DataFolder(folder.Path).Access.Removed);
    }

    [Fact]
    public void An_open_folder_with_foreign_files_is_not_taken_over()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("brief.txt"), "gehört nicht zu Windfang");
        Open(folder.Path);
        Assert.Contains("fremde Dateien", Assert.Throws<ConfigurationException>(() => new DataFolder(folder.Path)).Message);
        Assert.True(IsOpen(folder.Path)); // Rechte fremder Ordner bleiben, wie sie sind
    }

    [Theory]
    [InlineData("S-1-1-0", true)] // Jeder
    [InlineData("S-1-5-11", true)] // Authentifizierte Benutzer
    [InlineData("S-1-5-32-545", true)] // Benutzer
    [InlineData("S-1-5-21-1-2-3-513", true)] // Domänenbenutzer
    [InlineData("S-1-5-21-1-2-3-1513", false)]
    [InlineData("S-1-5-32-544", false)] // Administratoren
    [InlineData("S-1-5-18", false)] // System
    public void General_groups_are_recognised(string sid, bool broad) => Assert.Equal(broad, FolderGuard.IsBroad(sid));

    [Fact]
    public void The_service_account_is_known_before_the_service_exists()
    {
        // Öffentlich bekanntes Beispiel: NT SERVICE\TrustedInstaller
        Assert.Equal("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", FolderGuard.ServiceSid("TrustedInstaller"));
    }

    private static void Open(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.GroupRead);
            return;
        }
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        if (Directory.Exists(path))
        {
            var directory = new DirectoryInfo(path);
            var security = directory.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
        }
        else
        {
            var file = new FileInfo(path);
            var security = file.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, AccessControlType.Allow));
            file.SetAccessControl(security);
        }
    }

    private static bool IsOpen(string path)
    {
        if (!OperatingSystem.IsWindows()) return (File.GetUnixFileMode(path) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.GroupRead)) != 0;
        FileSystemSecurity security = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (FolderGuard.IsBroad(rule.IdentityReference.Value)) return true;
        }
        return false;
    }
}
