// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Commands;

/// <summary>Angaben zu <c>fetch</c>.</summary>
internal sealed record FetchOptions
{
    /// <summary>Strecke, Name oder Kennung.</summary>
    public required string Route { get; init; }

    /// <summary>Vorhandener Ordner, in den die Sendungen kommen.</summary>
    public required string To { get; init; }

    /// <summary>Nur diese Sendung, auch wenn sie schon abgeholt ist.</summary>
    public string? Shipment { get; init; }

    /// <summary>Das signierte Paket statt der einzelnen Dateien.</summary>
    public bool Package { get; init; }

    /// <summary>Dateien unmittelbar in den Ordner statt je Sendung in einen eigenen.</summary>
    public bool Flat { get; init; }

    /// <summary>Mit <see cref="Flat"/>: vorhandene Dateien gleichen Namens ersetzen.</summary>
    public bool Replace { get; init; }

    /// <summary>Unter Windows das Kennzeichen „aus dem Internet“ setzen.</summary>
    public bool Mark { get; init; } = true;
}

/// <summary>
/// Holt Freigegebenes ab. Sichtbar wird eine Sendung erst, wenn alle Dateien da sind und ihre Prüfsummen stimmen: Bis dahin liegt sie in <c>&lt;Nummer&gt;.part</c>, auch nach einem Abbruch,
/// und der nächste Lauf macht dort weiter.
/// </summary>
internal sealed class FetchCommand(RemoteServer server, IPackageCheck? packages, ITexts texts, TextWriter output, TextWriter warnings)
{
    /// <summary>Kopf, in dem der Server beim Herausgeben die Abholung nennt.</summary>
    public const string PickupHeader = "X-Windfang-Pickup";

    /// <summary>So oft darf eine Datei mit falscher Prüfsumme ankommen.</summary>
    private const int Tries = 3;

    /// <summary>Führt den Befehl aus und liefert den Rückgabewert.</summary>
    public async Task<int> RunAsync(FetchOptions options, CancellationToken ct = default)
    {
        var folder = Path.GetFullPath(options.To);
        if (!Directory.Exists(folder)) throw new ConfigurationException($"Den Ordner {folder} gibt es nicht. Er wird nicht angelegt, weil vielleicht nur ein Laufwerk fehlt.");
        using var turn = FolderTurn.Take(folder, "fetch");
        if (turn is null)
        {
            output.WriteLine($"Ein anderer Lauf von windfang fetch ist in {folder} noch nicht fertig.");
            return 0;
        }
        await server.CheckAsync(ct);
        var route = await server.RouteAsync(options.Route, "collect", ct);
        var ready = (await server.ListAsync("pickup", ct)).Select(RemoteShipment.Of).Where(s => s.RouteId == route.Id).ToList();
        // Abgeholt zählt schon, was der Server vollständig gesendet hat. Liegt davon hier noch etwas Unfertiges, kam es nicht an.
        var wanted = ready.Where(s => options.Shipment is { } number ? s.Number.Equals(number, StringComparison.OrdinalIgnoreCase) : s.State == "available" || (s.State == "collected" && Exists(PartOf(folder, s, options))))
            .OrderBy(s => s.Number.Length).ThenBy(s => s.Number, StringComparer.Ordinal).ToList();
        if (wanted.Count == 0)
        {
            if (options.Shipment is not null) throw new ConfigurationException($"{options.Shipment} liegt an der Strecke „{route.Name}“ nicht bereit.");
            output.WriteLine("Nichts abzuholen.");
            return 0;
        }

        var failed = 0;
        foreach (var shipment in wanted)
        {
            try
            {
                await FetchAsync(shipment, folder, options, ct);
            }
            catch (RemoteException ex) when (ex.Code == Core.Approval.ApprovalErrors.Reinspecting.Code)
            {
                output.WriteLine($"{shipment.Number}: Der Server prüft sie gerade mit neuen Signaturen. Sie kommt beim nächsten Lauf dran.");
            }
            catch (Exception ex) when (ex is ConfigurationException or RemoteException or HttpRequestException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                failed++;
                warnings.WriteLine($"{shipment.Number}: {server.Explain(ex)}");
            }
        }
        return failed == 0 ? 0 : 1;
    }

    private async Task FetchAsync(RemoteShipment shipment, string folder, FetchOptions options, CancellationToken ct)
    {
        if (!LocalName.IsUsable(shipment.Number)) throw new ConfigurationException("Der Server nennt eine unbrauchbare Nummer.");
        if (shipment.Files.Count == 0) shipment = await server.RetryAsync(() => server.ShipmentAsync(shipment.Id, ct), ct);
        if (shipment.Files.Count == 0 || shipment.Files.Any(f => f.Size < 0 || f.Sha256 is not { Length: 64 })) throw new ConfigurationException("Der Server nennt die Dateien nicht vollständig.");
        var needed = shipment.Files.Sum(f => f.Size);
        if (FreeBytes(folder) is { } free && free < needed) throw new ConfigurationException($"In {folder} ist zu wenig Platz: {needed >> 20} MB nötig, {free >> 20} MB frei.");
        if (options.Package) await FetchPackageAsync(shipment, folder, options, ct);
        else await FetchFilesAsync(shipment, folder, options, ct);
    }

    private async Task FetchFilesAsync(RemoteShipment shipment, string folder, FetchOptions options, CancellationToken ct)
    {
        if (shipment.Files.FirstOrDefault(f => !LocalName.IsUsable(f.Name)) is { } odd) throw new ConfigurationException($"„{ConsoleText.Clean(odd.Name)}“ taugt hier nicht als Dateiname. Mit --package geht es als Paket.");
        if (shipment.Files.GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice) throw new ConfigurationException($"„{twice.Key}“ kommt mehrfach vor. Mit --package geht es als Paket.");
        var target = options.Flat ? folder : Path.Combine(folder, shipment.Number);
        if (!options.Flat && Exists(target)) throw new ConfigurationException($"{target} gibt es schon.");
        if (options.Flat && !options.Replace)
        {
            foreach (var file in shipment.Files.Where(f => Exists(Path.Combine(folder, f.Name))))
            {
                if (await ShaAsync(Path.Combine(folder, file.Name), ct) != file.Sha256!.ToLowerInvariant()) throw new ConfigurationException($"{file.Name} gibt es in {folder} schon, mit anderem Inhalt. Mit --replace wird sie ersetzt.");
            }
        }

        var part = PartOf(folder, shipment, options);
        if (new FileInfo(part).LinkTarget is not null) throw new ConfigurationException($"{part} ist ein Verweis und gehört nicht dorthin.");
        Directory.CreateDirectory(part);
        var pickups = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in shipment.Files.OrderBy(f => f.Position))
        {
            if (await DownloadAsync($"shipments/{Uri.EscapeDataString(shipment.Id)}/files/{file.Position}/download", Path.Combine(part, file.Name), file, ct) is { } pickup) pickups[file.Id] = pickup;
        }
        foreach (var name in shipment.Files.Select(f => f.Name)) Mark(Path.Combine(part, name), options);
        foreach (var stray in Directory.EnumerateFiles(part).Where(p => shipment.Files.All(f => f.Name != Path.GetFileName(p)))) File.Delete(stray); // Reste eines früheren Laufs
        if (options.Flat)
        {
            foreach (var file in shipment.Files) File.Move(Path.Combine(part, file.Name), Path.Combine(folder, file.Name), overwrite: true); // Fremdes ist oben ausgeschlossen
            Directory.Delete(part);
        }
        else
        {
            Directory.Move(part, target);
        }
        output.WriteLine($"Abgeholt: {shipment.Number}, {ConsoleText.Amount(shipment.Files.Count, shipment.Files.Sum(f => f.Size))}, nach {target}");
        await ConfirmAsync(shipment, file => pickups.GetValueOrDefault(file.Id), ct);
    }

    private async Task FetchPackageAsync(RemoteShipment shipment, string folder, FetchOptions options, CancellationToken ct)
    {
        var part = PartOf(folder, shipment, options);
        if (new FileInfo(part).LinkTarget is not null) throw new ConfigurationException($"{part} ist ein Verweis und gehört nicht dorthin.");
        var name = "";
        string? pickup = null;
        await server.RetryAsync(async () =>
        {
            // Das Paket entsteht beim Abruf; nach einem Abbruch beginnt es deshalb von vorn.
            using var response = await server.DownloadAsync($"shipments/{Uri.EscapeDataString(shipment.Id)}/package", 0, null, ct);
            name = (response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName)?.Trim('"') ?? "";
            pickup = PickupOf(response) ?? pickup;
            await using var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.Asynchronous);
            var length = await CopyAsync(response, file, null, long.MaxValue, ct);
            if (response.Content.Headers.ContentLength is { } announced && announced != length) throw new IOException("Das Paket kam nicht vollständig an.");
            file.Flush(flushToDisk: true);
            return true;
        }, ct);
        if (!LocalName.IsUsable(name)) throw new ConfigurationException("Der Server nennt für das Paket keinen brauchbaren Namen.");
        var target = Path.Combine(folder, name);
        if (Exists(target)) throw new ConfigurationException($"{target} gibt es schon.");
        CheckedPackage package;
        try
        {
            package = await packages!.CheckAsync(part, null, ct);
        }
        catch (ApiException ex)
        {
            File.Delete(part);
            throw new ConfigurationException(PackageSummary.Explain(texts, ex));
        }
        var inside = package.Files.Select(f => (f.Name, Sha: f.Sha256.ToLowerInvariant())).Order();
        if (!inside.SequenceEqual(shipment.Files.Select(f => (f.Name, Sha: f.Sha256!.ToLowerInvariant())).Order())) throw new ConfigurationException("Das Paket enthält andere Dateien als die Sendung.");
        Mark(part, options);
        File.Move(part, target);
        output.WriteLine($"Abgeholt: {shipment.Number}, signiertes Paket, nach {target}");
        output.WriteLine($"Fingerabdruck des Absenders: {package.Fingerprint}");
        await ConfirmAsync(shipment, _ => pickup, ct);
    }

    /// <summary>Lädt eine Datei fertig, auch wenn schon ein Teil da ist, und prüft sie. Liefert die Kennung der Abholung.</summary>
    private async Task<string?> DownloadAsync(string url, string path, RemoteFile expected, CancellationToken ct)
    {
        if (new FileInfo(path).LinkTarget is not null) throw new ConfigurationException($"{path} ist ein Verweis und gehört nicht dorthin.");
        string? pickup = null;
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Auch wenn alles da ist, holt er das letzte Byte noch einmal: Ohne Abruf gäbe es keine Abholung, die er bestätigen könnte.
        await ReuseAsync(file, hash, expected.Size, ct);
        var (since, attempt, damaged) = (Stopwatch.StartNew(), 0, 0);
        while (true)
        {
            var before = file.Position;
            try
            {
                using var response = await server.DownloadAsync(url, file.Position, expected.Sha256, ct);
                pickup = PickupOf(response) ?? pickup;
                if (file.Position > 0 && (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != file.Position)) Restart(file, hash);
                await CopyAsync(response, file, hash, expected.Size - file.Position, ct);
                if (file.Position < expected.Size) throw new IOException("Die Verbindung brach ab.");
                file.Flush(flushToDisk: true);
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) == expected.Sha256!.ToLowerInvariant()) return pickup;
                Restart(file, hash);
                if (++damaged >= Tries) throw new ConfigurationException($"{expected.Name} kommt mit einer falschen Prüfsumme an.");
            }
            catch (Exception ex) when (RemoteServer.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                if (file.Position > before) (since, attempt) = (Stopwatch.StartNew(), 0);
                if (!await server.PauseAsync(ex, attempt++, since, ct: ct)) throw;
            }
        }
    }

    private static async Task ReuseAsync(FileStream file, IncrementalHash hash, long size, CancellationToken ct)
    {
        var usable = Math.Min(file.Length, Math.Max(0, size - 1));
        file.SetLength(usable);
        var buffer = new byte[1 << 20];
        while (await file.ReadAsync(buffer, ct) is > 0 and var read) hash.AppendData(buffer, 0, read);
    }

    private static void Restart(FileStream file, IncrementalHash hash)
    {
        file.SetLength(0);
        file.Position = 0;
        _ = hash.GetHashAndReset();
    }

    /// <summary>Schreibt eine Antwort weg, höchstens <paramref name="limit"/> Byte. Steht sie zu lange still, ist das eine Störung.</summary>
    private async Task<long> CopyAsync(HttpResponseMessage response, FileStream file, IncrementalHash? hash, long limit, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(server.Stall);
        var copied = 0L;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timer.Token);
            var buffer = new byte[1 << 20];
            while (await stream.ReadAsync(buffer, timer.Token) is > 0 and var read)
            {
                timer.CancelAfter(server.Stall);
                if (copied + read > limit) throw new ConfigurationException("Der Server schickt mehr als angekündigt.");
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                hash?.AppendData(buffer, 0, read);
                copied += read;
            }
            return copied;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private async Task ConfirmAsync(RemoteShipment shipment, Func<RemoteFile, string?> pickupOf, CancellationToken ct)
    {
        foreach (var file in shipment.Files)
        {
            var pickup = pickupOf(file) ?? throw new ConfigurationException("Alles ist da, aber der Server nennt keine Abholung, die sich bestätigen ließe.");
            await server.RetryAsync(() => server.PostAsync($"pickups/{Uri.EscapeDataString(pickup)}/confirm", new { fileId = file.Id, sha256 = file.Sha256!.ToLowerInvariant() }, ct), ct);
        }
    }

    private void Mark(string path, FetchOptions options)
    {
        if (options.Mark && !DownloadMark.Set(path)) warnings.WriteLine($"{Path.GetFileName(path)}: Das Kennzeichen „aus dem Internet“ ließ sich hier nicht setzen.");
    }

    private static string? PickupOf(HttpResponseMessage response) => response.Headers.TryGetValues(PickupHeader, out var values) ? values.FirstOrDefault() : null;

    private static async Task<string> ShaAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
    }

    /// <summary>Freier Platz; <c>null</c>, wenn das System ihn nicht nennt, unter Windows zum Beispiel bei <c>\\server\freigabe</c>.</summary>
    private static long? FreeBytes(string folder)
    {
        try
        {
            return new DriveInfo(folder).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Wo etwas liegt, solange es nicht vollständig ist.</summary>
    private static string PartOf(string folder, RemoteShipment shipment, FetchOptions options) => Path.Combine(folder, shipment.Number + (options.Package ? ".package.part" : ".part"));

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

}
