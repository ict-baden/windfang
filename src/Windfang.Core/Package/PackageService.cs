// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;

namespace Windfang.Core.Package;

/// <summary>Schreibt signierte Pakete und hält den Schlüssel dazu.</summary>
public sealed class PackageService : IPackages
{
    private const string Purpose = "package.identity";
    private const int MaxKnown = 2000;

    private readonly Db _db;
    private readonly IVault _vault;
    private readonly IShipments _shipments;
    private readonly IRoutes _routes;
    private readonly IInspections _inspections;
    private readonly IApprovals _approvals;
    private readonly ISecretProtector _secrets;
    private readonly ISettings _settings;
    private readonly ITexts _texts;
    private readonly IAuditLog _audit;
    private readonly Clock _clock;

    /// <summary>CRC-32 schon gelesener Inhalte nach SHA-256: Wer einen Abruf wiederholt, wartet nicht noch einmal.</summary>
    private readonly ConcurrentDictionary<string, uint> _known = new(StringComparer.Ordinal);

    /// <summary>Wird vom Modul angemeldet.</summary>
    public PackageService(Db db, IVault vault, IShipments shipments, IRoutes routes, IInspections inspections, IApprovals approvals, ISecretProtector secrets, ISettings settings, ITexts texts, IAuditLog audit, Clock clock) =>
        (_db, _vault, _shipments, _routes, _inspections, _approvals, _secrets, _settings, _texts, _audit, _clock) = (db, vault, shipments, routes, inspections, approvals, secrets, settings, texts, audit, clock);

    /// <inheritdoc/>
    public async Task WriteAsync(ReleaseTicket ticket, Stream target, CancellationToken ct = default)
    {
        await using var package = await PrepareAsync(ticket, ct);
        await package.WriteAsync(target, _ => Task.CompletedTask, ct);
    }

    /// <inheritdoc/>
    public async Task<long> SizeAsync(ReleaseTicket ticket, CancellationToken ct = default)
    {
        await using var package = await PrepareAsync(ticket, ct);
        return package.Size;
    }

    /// <summary>
    /// Bereitet ein Paket vor: öffnet alle Inhalte, solange der Schein gilt, liest sie einmal ganz und vergleicht ihre Prüfsumme mit der freigegebenen. Erst danach steht das unterschriebene
    /// Verzeichnis fest. Ein beschädigter Inhalt fällt so auf, bevor das erste Byte hinausgeht.
    /// </summary>
    public async Task<PreparedPackage> PrepareAsync(ReleaseTicket ticket, CancellationToken ct = default)
    {
        var contents = new List<IVaultContent>();
        try
        {
            foreach (var file in ticket.Files) contents.Add(await _vault.OpenForPickupAsync(ticket, file.FileId, ct));
            var checksums = new List<uint>();
            for (var i = 0; i < contents.Count; i++) checksums.Add(await ChecksumAsync(contents[i], ticket.Files[i], ct));

            var general = await _settings.GetAsync<GeneralSettings>(ct);
            using var key = await KeyAsync(ct);
            var publicKey = key.ExportSubjectPublicKeyInfoPem();
            var server = new PackageServer(general.InstanceName, PackageKeys.Fingerprint(key.ExportSubjectPublicKeyInfo()), publicKey);
            var manifest = await _db.ReadAsync(r => DescribeAsync(r, ticket, checksums, server), ct);
            var slip = Encoding.UTF8.GetBytes(SlipDocument.Write(manifest, _texts, general.DefaultLanguage, general.Zone()));
            manifest = manifest with { Slip = new PackagePart(PackageNames.Slip, slip.Length, Hex(SHA256.HashData(slip)), Hex(PackageCrc.Of(slip))) };
            var json = PackageJson.Write(manifest);
            if (json.Length > PackageJson.MaxBytes) throw new InvalidOperationException($"Das Verzeichnis des Pakets hat {json.Length} Byte, mehr als ein Leser annimmt.");
            var signature = PackageKeys.Sign(key, json);
            return new PreparedPackage(ticket, contents, PackageReader.Layout(manifest, json, signature), [json, signature, slip]);
        }
        catch
        {
            foreach (var content in contents) await content.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<PackageIdentity> IdentityAsync(CancellationToken ct = default)
    {
        var row = await RowAsync(ct);
        return new PackageIdentity((await _settings.GetAsync<GeneralSettings>(ct)).InstanceName, row.Fingerprint, row.PublicKey, row.CreatedAt);
    }

    private async Task<RSA> KeyAsync(CancellationToken ct)
    {
        var key = RSA.Create();
        try
        {
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(_secrets.Unprotect(Purpose, (await RowAsync(ct)).Secret)), out _);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Der Schlüssel entsteht beim ersten Gebrauch. Er bleibt: Wer Pakete prüft, vergleicht seinen Fingerabdruck.</summary>
    private async Task<Row> RowAsync(CancellationToken ct)
    {
        const string Select = "SELECT public_key, fingerprint, secret, created_at FROM package_identity WHERE id = 'self'";
        if (await _db.ReadAsync(r => r.FirstAsync<Row>(Select), ct) is { } known) return known;
        using var key = RSA.Create(PackageKeys.Bits); // vor der Transaktion: Das dauert
        var fresh = new Row
        {
            PublicKey = key.ExportSubjectPublicKeyInfoPem(), Fingerprint = PackageKeys.Fingerprint(key.ExportSubjectPublicKeyInfo()), Secret = _secrets.Protect(Purpose, Convert.ToBase64String(key.ExportPkcs8PrivateKey())), CreatedAt = _clock.Now,
        };
        return await _db.WriteAsync(async tx =>
        {
            // Zwei zugleich: Es gilt der Schlüssel, der zuerst gespeichert war.
            if (await tx.ExecuteAsync("INSERT INTO package_identity (id, public_key, fingerprint, secret, created_at) VALUES ('self', @PublicKey, @Fingerprint, @Secret, @CreatedAt) ON CONFLICT (id) DO NOTHING", fresh) == 0) return (await tx.FirstAsync<Row>(Select))!;
            await _audit.AppendAsync(tx, Actor.System(), new AuditEntry("package", "package.keyCreated") { Details = new { fresh.Fingerprint } });
            return fresh;
        }, ct);
    }

    private async Task<uint> ChecksumAsync(IVaultContent content, ReleasedFile file, CancellationToken ct)
    {
        if (content.Length != file.Size) throw VaultErrors.Corrupt.Error();
        if (_known.TryGetValue(file.Sha256, out var known)) return known;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var crc = new PackageCrc();
        await foreach (var part in PreparedPackage.ReadAsync(content, ct))
        {
            hash.AppendData(part.Span);
            crc.Append(part.Span);
        }
        if (Hex(hash.GetHashAndReset()) != file.Sha256) throw VaultErrors.Corrupt.Error();
        if (_known.Count >= MaxKnown) _known.Clear();
        return _known[file.Sha256] = crc.Value;
    }

    private async Task<PackageManifest> DescribeAsync(DbSession session, ReleaseTicket ticket, IReadOnlyList<uint> checksums, PackageServer server)
    {
        var shipment = await _shipments.GetAsync(session, ticket.ShipmentId) ?? throw CommonErrors.NotFound.Error();
        var route = await _routes.GetAsync(session, shipment.RouteId) ?? throw CommonErrors.NotFound.Error();
        var files = (await _shipments.FilesAsync(session, shipment.Id)).ToDictionary(f => f.Id, StringComparer.Ordinal);
        // Der Schein sagt, was hinausgeht; passt der Bestand nicht mehr dazu, geht nichts hinaus.
        if (shipment.ManifestSha256 != ticket.ManifestSha256 || files.Count != ticket.Files.Count || ticket.Files.Any(f => !files.TryGetValue(f.FileId, out var now) || (now.Position, now.Name, now.Size, now.Sha256) != (f.Position, f.Name, f.Size, f.Sha256)))
            throw ApprovalErrors.NotReleased.With(("reason", "ticket"));
        var runs = (await _inspections.RunsAsync(session, shipment.Id)).Where(r => r.State is InspectionState.Done or InspectionState.Failed).GroupBy(r => r.FileId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.MaxBy(r => r.Run)!, StringComparer.Ordinal);
        return new PackageManifest
        {
            Format = PackageManifest.FormatName, Version = PackageManifest.CurrentVersion, CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(ticket.IssuedAt.ToUnixTimeMilliseconds()), Server = server, CollectedBy = PackagePerson.Of(ticket.Actor.ToRef()),
            Shipment = new PackageShipment(shipment.Id, shipment.Number, shipment.Subject, shipment.Purpose, new PackageRoute(route.Id, route.Name, route.From, route.To), PackagePerson.Of(shipment.Sender), shipment.SubmittedAt, ticket.ManifestSha256),
            Slip = new PackagePart(PackageNames.Slip, 0, "", ""),
            Files =
            [
                .. ticket.Files.Select((f, i) => new PackageFile
                {
                    Position = f.Position, Path = PackageNames.PathOf(f.Position, f.Name), Name = f.Name, Size = f.Size, Sha256 = f.Sha256, Crc32 = Hex(checksums[i]), VendorSha256 = files[f.FileId].VendorSha256, TypeId = files[f.FileId].TypeId,
                    Verdict = files[f.FileId].Verdict, Check = runs.TryGetValue(f.FileId, out var run) ? Check(run) : null,
                }),
            ],
            Decisions = [.. (await _approvals.DecisionsAsync(session, shipment.Id)).Select(d => new PackageDecision(d.At, PackagePerson.Of(d.Person), d.OnBehalfOf is { } other ? PackagePerson.Of(other) : null, d.Kind, d.Reason, d.Own))],
        };
    }

    private static PackageCheck Check(InspectionInfo run) => new(run.FinishedAt, run.Report?.RulesVersion, run.Report?.Complete ?? false,
        [.. (run.Report?.Findings ?? []).Select(f => new PackageFinding(f.Id, f.Verdict, f.Path, f.Values))], [.. run.Scans.Select(s => new PackageScan(s.ScannerName, s.Outcome, s.Threat, s.Reason, s.EngineVersion, s.SignaturesAt))]);

    private static string Hex(uint crc) => crc.ToString("x8", CultureInfo.InvariantCulture);

    private static string Hex(byte[] hash) => Convert.ToHexStringLower(hash);

    private sealed class Row
    {
        public string PublicKey { get; set; } = "";
        public string Fingerprint { get; set; } = "";
        public string Secret { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
    }
}

/// <summary>Fertig vorbereitetes Paket mit offenen Inhalten; nach Gebrauch schließen.</summary>
public sealed class PreparedPackage : IAsyncDisposable
{
    private const int PartBytes = 1 << 20;

    private readonly ReleaseTicket _ticket;
    private readonly IReadOnlyList<IVaultContent> _contents;
    private readonly PackageLayout _layout;
    private readonly IReadOnlyList<byte[]> _parts;

    internal PreparedPackage(ReleaseTicket ticket, IReadOnlyList<IVaultContent> contents, PackageLayout layout, IReadOnlyList<byte[]> parts) => (_ticket, _contents, _layout, _parts) = (ticket, contents, layout, parts);

    /// <summary>Genaue Größe in Byte.</summary>
    public long Size => _layout.Size;

    /// <summary>Inhalt, für den es vorbereitet ist.</summary>
    public string ManifestSha256 => _ticket.ManifestSha256;

    /// <summary>Name zum Speichern, z. B. <c>W-2041.windfang.zip</c>.</summary>
    public string FileName => $"{_ticket.Number}.windfang.zip";

    /// <summary>Schreibt das Paket in einem Durchgang.</summary>
    /// <param name="target">Ziel.</param>
    /// <param name="ongoing">Wirft, wenn nichts mehr hinausgehen darf (<see cref="IPickups.RequireOngoingAsync"/>); gefragt wird vor jeder Datei und in großen vor jedem Abschnitt.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task WriteAsync(Stream target, Func<CancellationToken, Task> ongoing, CancellationToken ct = default)
    {
        for (var i = 0; i < _parts.Count; i++)
        {
            await target.WriteAsync(_layout.LocalHeader(i), ct);
            await target.WriteAsync(_parts[i], ct);
        }
        for (var i = 0; i < _contents.Count; i++)
        {
            await ongoing(ct);
            var sent = 0L;
            await target.WriteAsync(_layout.LocalHeader(_parts.Count + i), ct);
            await foreach (var part in ReadAsync(_contents[i], ct))
            {
                if (sent + part.Length > PickupSegment.Bytes)
                {
                    await ongoing(ct);
                    sent = 0;
                }
                await target.WriteAsync(part, ct);
                sent += part.Length;
            }
        }
        await target.WriteAsync(_layout.End, ct);
        await target.FlushAsync(ct);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        foreach (var content in _contents) await content.DisposeAsync();
    }

    /// <summary>Ein Inhalt in Stücken; jedes gilt bis zum nächsten. Hört er vorzeitig auf, ist er beschädigt.</summary>
    internal static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync(IInspectionSource content, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(PartBytes, Math.Max(1, content.Length)));
        try
        {
            for (long at = 0; at < content.Length;)
            {
                var read = await content.ReadAsync(at, buffer.AsMemory(0, (int)Math.Min(buffer.Length, content.Length - at)), ct);
                if (read <= 0) throw VaultErrors.Corrupt.Error();
                yield return buffer.AsMemory(0, read);
                at += read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
