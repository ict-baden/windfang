// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Inhaltsverzeichnis einer Sicherung (<c>manifest.json</c>).</summary>
internal sealed record BackupManifest
{
    public const int CurrentFormat = 1;

    public required int Format { get; init; }
    public required string Product { get; init; }
    public required string Version { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string DatabaseSha256 { get; init; }
    public required long DatabaseBytes { get; init; }

    /// <summary>Kennung des Hauptschlüssels, mit dem Geheimnisse in dieser Datenbank verschlüsselt sind.</summary>
    public required string KeyId { get; init; }

    /// <summary>Der Hauptschlüssel liegt mit in der Sicherung.</summary>
    public required bool IncludesKey { get; init; }
}

/// <summary>
/// Sicherung der SQLite-Datenbank im laufenden Betrieb: ein ZIP aus Datenbankabbild und Inhaltsverzeichnis. PostgreSQL wird mit
/// seinen eigenen Werkzeugen gesichert.
/// </summary>
internal sealed class BackupService(Db db, DataFolder folder, MasterKey key, IAuditLog audit, Clock clock, ILogger<BackupService> log)
{
    private const string DatabaseEntry = "windfang.db";
    private const string ManifestEntry = "manifest.json";
    private const string KeyEntry = MasterKey.FileName;
    internal const string AutomaticPrefix = "automatisch-";
    internal const string UpgradePrefix = "vor-aktualisierung-";
    internal const string RestorePrefix = "vor-wiederherstellung-";
    private const int KeepUpgradeBackups = 3;

    /// <summary>Eigene Zertifizierungsstelle: ohne sie müssten alle Rechner beider Seiten einer neuen vertrauen. Geheimes darin ist verschlüsselt.</summary>
    private static readonly string[] CertificateFiles = [ClientAuthority.AuthorityFile, ClientAuthority.AuthorityKeyFile, ClientAuthority.ServerFile];

    /// <summary>Sichert in eine Datei; ohne Angabe in den Ordner <c>backup</c>. Liefert den Pfad.</summary>
    public async Task<string> CreateAsync(Actor actor, string? target, bool includeKey, CancellationToken ct = default)
    {
        var path = await WriteAsync(target ?? DefaultTarget("windfang-"), includeKey, ct);
        await audit.WriteAsync(actor, new AuditEntry("operations", "backup.created") { Details = new { file = Path.GetFileName(path), includesKey = includeKey, bytes = new FileInfo(path).Length } }, ct);
        return path;
    }

    /// <summary>Sicherung vor einer Schemaänderung; behält die letzten drei.</summary>
    public async Task BeforeUpgradeAsync(CancellationToken ct = default)
    {
        if (db.Dialect is not SqliteDialect)
        {
            log.LogWarning("Die Datenbank wird aktualisiert. PostgreSQL sichert Windfang nicht selbst; vor einer Aktualisierung pg_dump ausführen.");
            return;
        }
        var path = await WriteAsync(DefaultTarget(UpgradePrefix), includeKey: false, ct);
        log.LogInformation("Sicherung vor der Aktualisierung der Datenbank: {Path}", path);
        foreach (var old in Directory.GetFiles(folder.Backups, UpgradePrefix + "*.zip").OrderDescending(StringComparer.Ordinal).Skip(KeepUpgradeBackups)) File.Delete(old);
    }

    /// <summary>Datei im Ordner <c>backup</c> mit Datum und Uhrzeit im Namen.</summary>
    internal string DefaultTarget(string prefix) => Path.Combine(folder.Backups, $"{prefix}{clock.Now:yyyyMMdd-HHmmss-fff}.zip");

    private async Task<string> WriteAsync(string target, bool includeKey, CancellationToken ct)
    {
        if (db.Dialect is not SqliteDialect sqlite) throw new ConfigurationException("Diese Sicherung gibt es nur für SQLite. PostgreSQL bitte mit pg_dump sichern (docs/backup.md).");
        target = Path.GetFullPath(target);
        if (File.Exists(target)) throw new ConfigurationException($"Die Datei gibt es schon: {target}");
        folder.CreateFolder(Path.GetDirectoryName(target)!);
        var copy = Path.Combine(folder.Temp, $"{Ids.New()}.db");
        var partial = target + ".teil";
        try
        {
            await sqlite.CopyToAsync(copy, ct);
            var problems = SqliteDialect.CheckFile(copy);
            if (problems.Count > 0) throw new InvalidDataException($"Die Datenbank ist beschädigt, die Sicherung wurde abgebrochen: {problems[0]}");
            var manifest = new BackupManifest
            {
                Format = BackupManifest.CurrentFormat,
                Product = ProductInfo.Name,
                Version = ProductInfo.Version,
                CreatedAt = clock.Now,
                DatabaseSha256 = await ShaAsync(copy, ct),
                DatabaseBytes = new FileInfo(copy).Length,
                KeyId = key.Id,
                IncludesKey = includeKey,
            };
            DataFolder.WritePrivateFile(partial, []); // legt die Datei mit engen Rechten an; sie enthält alle Daten
            await using (var stream = new FileStream(partial, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    await AddAsync(zip, ManifestEntry, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(manifest, WindfangJson.Column)), ct);
                    await using (var data = File.OpenRead(copy)) await AddAsync(zip, DatabaseEntry, data, ct);
                    foreach (var file in CertificateFiles.Where(f => File.Exists(Path.Combine(folder.Certificates, f)))) await AddAsync(zip, $"{DataFolder.CertificatesName}/{file}", new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(folder.Certificates, file), ct)), ct);
                    if (includeKey) await AddAsync(zip, KeyEntry, new MemoryStream(key.Export()), ct);
                }
                stream.Flush(flushToDisk: true);
            }
            File.Move(partial, target);
            return target;
        }
        finally
        {
            File.Delete(copy);
            File.Delete(partial);
        }
    }

    /// <summary>
    /// Spielt eine Sicherung zurück, bevor Dienste laufen: prüft sie vollständig, legt die bisherige Datenbank beiseite und vermerkt in der
    /// neuen, dass die Module noch aufräumen müssen (<see cref="RestoreCleanupService"/>). Scheitert ein Schritt, gilt wieder der bisherige
    /// Stand. Der Aufrufer stellt sicher, dass kein Server den Ordner benutzt. Liefert Hinweise für die Konsole.
    /// </summary>
    public static async Task<RestoreResult> RestoreAsync(string file, DataFolder folder, ModuleCatalog modules, WindfangOptions options, Clock clock, CancellationToken ct = default)
    {
        if (options.Database.Kind != DatabaseKind.Sqlite) throw new ConfigurationException("Zurückspielen geht nur für SQLite. PostgreSQL bitte mit pg_restore zurückspielen (docs/backup.md).");
        var stamp = clock.Now.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture);
        var fresh = Path.Combine(folder.Temp, $"{Ids.New()}.db");
        var moved = new List<(string From, string To)>(); // für den Rückweg
        var written = new List<string>(); // ebenso: was es vorher dort nicht gab
        var keptCertificates = Path.Combine(folder.Backups, $"{DataFolder.CertificatesName}-{RestorePrefix}{stamp}");
        try
        {
            BackupManifest manifest;
            byte[]? keyFile = null;
            var certificates = new Dictionary<string, byte[]>();
            using (var zip = OpenZip(file))
            {
                manifest = await ReadManifestAsync(zip, ct);
                var database = zip.GetEntry(DatabaseEntry) ?? throw new ConfigurationException("In der Sicherung fehlt die Datenbank.");
                DataFolder.WritePrivateFile(fresh, []);
                await using (var source = await database.OpenAsync(ct))
                await using (var target = new FileStream(fresh, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    await source.CopyToAsync(target, ct);
                }
                if (manifest.IncludesKey && zip.GetEntry(KeyEntry) is { Length: > 0 and < 1024 } entry) keyFile = await ReadAsync(entry, ct);
                foreach (var name in CertificateFiles)
                {
                    if (zip.GetEntry($"{DataFolder.CertificatesName}/{name}") is { Length: > 0 and < 64 * 1024 } part) certificates[name] = await ReadAsync(part, ct);
                }
            }
            if (await ShaAsync(fresh, ct) != manifest.DatabaseSha256) throw new ConfigurationException("Die Sicherung ist beschädigt: Die Prüfsumme der Datenbank stimmt nicht.");
            var problems = SqliteDialect.CheckFile(fresh);
            if (problems.Count > 0) throw new ConfigurationException($"Die Datenbank in der Sicherung ist beschädigt: {problems[0]}");
            var marker = new RestoreMarker(Ids.New(), clock.Now, Path.GetFileName(file), manifest.CreatedAt, manifest.Version);
            Prepare(fresh, modules, marker);

            var notes = new List<string>();
            var current = folder.Path(DatabaseOptions.SqliteFileName);
            var kept = Path.Combine(folder.Backups, $"{RestorePrefix}{stamp}.db");
            folder.CreateFolder(folder.Backups);
            // Zuerst das Schreibprotokoll und jede Datei für sich: Bliebe ein fremdes „-wal“ liegen, spielte SQLite es in die neue Datenbank ein.
            foreach (var suffix in SqliteDialect.SideFiles.Append(""))
            {
                if (File.Exists(current + suffix)) Move(current + suffix, kept + suffix);
            }
            if (moved.Count > 0) notes.Add($"Bisherige Datenbank aufgehoben: {kept}");
            if (SqliteDialect.SideFiles.Append("").FirstOrDefault(s => File.Exists(current + s)) is { } left) throw new IOException($"Diese Datei ließ sich nicht beiseitelegen: {current + left}");
            Move(fresh, current);
            var otherKey = false;
            if (keyFile is not null && string.IsNullOrWhiteSpace(options.MasterKey))
            {
                var keyPath = folder.Path(MasterKey.FileName);
                if (File.Exists(keyPath))
                {
                    if (!File.ReadAllBytes(keyPath).AsSpan().SequenceEqual(keyFile))
                    {
                        var keptKey = Path.Combine(folder.Backups, $"{MasterKey.FileName}-vor-wiederherstellung-{stamp}");
                        Move(keyPath, keptKey);
                        notes.Add($"Bisheriger Hauptschlüssel aufgehoben: {keptKey}");
                        otherKey = true;
                    }
                }
                Write(keyPath, keyFile);
            }
            CheckRestored(current, marker);
            RestoreCertificates(otherKey);
            var keyId = MasterKey.Load(options, folder).Id;
            if (keyId != manifest.KeyId)
            {
                notes.Add("Achtung: Der Hauptschlüssel passt nicht zu dieser Sicherung. Gespeicherte Geheimnisse (Mailkennwort, Anmeldedienste …) müssen neu eingegeben "
                    + $"oder die passende Datei „{MasterKey.FileName}“ muss in den Datenordner gelegt werden."
                    + (certificates.Count > 0 ? " Ohne sie lässt sich auch die eigene Zertifizierungsstelle nicht öffnen, und der Server startet nicht." : ""));
            }
            return new RestoreResult(manifest.CreatedAt, manifest.Version, notes);

            // Die Rechner im Netz vertrauen der Stelle aus der Sicherung. Hat ein frischer Server schon eine eigene angelegt, weicht sie, sonst müsste jemand jeden Rechner besuchen.
            void RestoreCertificates(bool keyReplaced)
            {
                var present = CertificateFiles.Where(f => File.Exists(Path.Combine(folder.Certificates, f))).ToList();
                // Dieselbe Stelle: Das Serverzertifikat hier kann neuer sein als das gesicherte.
                if (certificates.Count > 0 ? new[] { ClientAuthority.AuthorityFile, ClientAuthority.AuthorityKeyFile }.All(Same) : !keyReplaced) return;
                if (present.Count > 0)
                {
                    folder.CreateFolder(keptCertificates);
                    foreach (var name in present) Move(Path.Combine(folder.Certificates, name), Path.Combine(keptCertificates, name));
                    notes.Add(certificates.Count > 0
                        ? $"Bisherige Zertifizierungsstelle aufgehoben: {keptCertificates}. Rechner, die ihr schon vertrauen, brauchen jetzt die aus der Sicherung."
                        : $"Bisherige Zertifizierungsstelle aufgehoben: {keptCertificates}. Sie passt nicht zum Hauptschlüssel aus der Sicherung, und die Sicherung enthält keine andere.");
                }
                if (certificates.Count == 0) return;
                folder.CreateFolder(folder.Certificates);
                foreach (var (name, content) in certificates) Write(Path.Combine(folder.Certificates, name), content);
                notes.Add("Eigene Zertifizierungsstelle zurückgeholt.");

                bool Same(string name) => present.Contains(name) && certificates.TryGetValue(name, out var saved) && File.ReadAllBytes(Path.Combine(folder.Certificates, name)).AsSpan().SequenceEqual(saved);
            }
        }
        catch when (moved.Count > 0)
        {
            var current = folder.Path(DatabaseOptions.SqliteFileName);
            foreach (var suffix in SqliteDialect.SideFiles) File.Delete(current + suffix); // vom Prüfen der neuen Datenbank
            foreach (var path in written) File.Delete(path);
            foreach (var (from, to) in Enumerable.Reverse(moved)) File.Move(to, from, overwrite: true);
            if (Directory.Exists(keptCertificates)) Directory.Delete(keptCertificates);
            throw;
        }
        finally
        {
            File.Delete(fresh);
        }

        void Move(string from, string to)
        {
            File.Move(from, to);
            moved.Add((from, to));
        }

        void Write(string path, byte[] content)
        {
            if (!File.Exists(path)) written.Add(path);
            DataFolder.WritePrivateFile(path, content);
        }
    }

    /// <summary>Prüft das Schema gegen dieses Programm und hinterlegt den Merker, nach dem der nächste Start aufräumt.</summary>
    private static void Prepare(string path, ModuleCatalog modules, RestoreMarker marker)
    {
        using var connection = OpenFile(path);
        var known = modules.Migrations.Select(m => (m.Module, m.Number)).ToHashSet();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT module, number FROM schema_migrations";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (!known.Contains((reader.GetString(0), reader.GetInt32(1))))
                {
                    throw new ConfigurationException($"Die Sicherung stammt von einer neueren Fassung (Schema {reader.GetString(0)} {reader.GetInt32(1)}). Bitte zuerst Windfang aktualisieren.");
                }
            }
        }
        using var mark = connection.CreateCommand();
        mark.CommandText = "INSERT INTO server_values (name, value, updated_at) VALUES ($name, $value, $at) ON CONFLICT (name) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at";
        mark.Parameters.AddWithValue("$name", RestoreMarker.Name);
        mark.Parameters.AddWithValue("$value", WindfangJson.Write(marker));
        mark.Parameters.AddWithValue("$at", marker.At.ToUnixTimeMilliseconds());
        mark.ExecuteNonQuery();
    }

    /// <summary>Öffnet die eingesetzte Datenbank und sucht den Merker: Nur dann ist sie wirklich die aus der Sicherung.</summary>
    private static void CheckRestored(string path, RestoreMarker marker)
    {
        string? found;
        using (var connection = OpenFile(path))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT value FROM server_values WHERE name = $name";
            command.Parameters.AddWithValue("$name", RestoreMarker.Name);
            found = command.ExecuteScalar() as string;
        }
        var problems = SqliteDialect.CheckFile(path);
        if (problems.Count > 0 || WindfangJson.Read<RestoreMarker>(found)?.Id != marker.Id)
        {
            throw new ConfigurationException("Die eingesetzte Datenbank entspricht nicht der Sicherung. Der bisherige Stand gilt weiter; bitte prüfen, ob ein anderes Programm den Datenordner benutzt.");
        }
    }

    private static SqliteConnection OpenFile(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static ZipArchive OpenZip(string file)
    {
        if (!File.Exists(file)) throw new ConfigurationException($"Die Sicherung gibt es nicht: {file}");
        try
        {
            return ZipFile.OpenRead(file);
        }
        catch (InvalidDataException)
        {
            throw new ConfigurationException("Die Datei ist keine Sicherung von Windfang oder unvollständig.");
        }
    }

    private static async Task<BackupManifest> ReadManifestAsync(ZipArchive zip, CancellationToken ct)
    {
        BackupManifest? manifest = null;
        if (zip.GetEntry(ManifestEntry) is { } entry)
        {
            await using var stream = await entry.OpenAsync(ct);
            try
            {
                manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, WindfangJson.Column, ct);
            }
            catch (JsonException)
            {
                // unten gemeldet
            }
        }
        if (manifest is null || manifest.Product != ProductInfo.Name) throw new ConfigurationException("Die Datei ist keine Sicherung von Windfang.");
        if (manifest.Format != BackupManifest.CurrentFormat) throw new ConfigurationException($"Die Sicherung hat ein neueres Format ({manifest.Format}). Bitte zuerst Windfang aktualisieren.");
        return manifest;
    }

    private static async Task<byte[]> ReadAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        await using var stream = await entry.OpenAsync(ct);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        return memory.ToArray();
    }

    private static async Task AddAsync(ZipArchive zip, string name, Stream content, CancellationToken ct)
    {
        await using var target = await zip.CreateEntry(name, CompressionLevel.Fastest).OpenAsync(ct);
        await content.CopyToAsync(target, ct);
    }

    private static async Task<string> ShaAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }
}

/// <summary>Ergebnis einer Wiederherstellung.</summary>
internal sealed record RestoreResult(DateTimeOffset CreatedAt, string Version, IReadOnlyList<string> Notes);
