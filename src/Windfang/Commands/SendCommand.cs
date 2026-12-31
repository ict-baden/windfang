// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Shipments;

namespace Windfang.Commands;

/// <summary>Was mit einer abgegebenen Datei am alten Ort geschieht.</summary>
internal enum AfterSending
{
    /// <summary>Nichts.</summary>
    Keep,

    /// <summary>Verschieben nach <c>sent/&lt;Nummer&gt;</c>.</summary>
    Move,

    /// <summary>Löschen.</summary>
    Delete,
}

/// <summary>Angaben zu <c>send</c>.</summary>
internal sealed record SendOptions
{
    /// <summary>Datei oder Ordner.</summary>
    public required string Source { get; init; }

    /// <summary>Strecke, Name oder Kennung.</summary>
    public required string Route { get; init; }

    /// <summary>Wozu die Dateien gebraucht werden.</summary>
    public required string Reason { get; init; }

    /// <summary>Betreff; sonst der Name der Datei oder des Ordners.</summary>
    public string? Subject { get; init; }

    /// <summary>Prüfsumme des Herstellers, nur bei einer einzelnen Datei.</summary>
    public string? VendorSha256 { get; init; }

    /// <summary>Auf Prüfung und Freigabe warten, höchstens so lange.</summary>
    public TimeSpan? Wait { get; init; }

    /// <summary>Was danach mit den Dateien geschieht.</summary>
    public AfterSending Then { get; init; }

    /// <summary>So lange muss eine Datei unverändert sein, bevor sie zählt.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Gibt Dateien von der Befehlszeile ab: in Stücken, mit Prüfsummen, über Störungen hinweg.</summary>
internal sealed class SendCommand(RemoteServer server, ITexts texts, TextWriter output, TextWriter warnings)
{
    /// <summary>Unterordner für Abgegebenes bei <see cref="AfterSending.Move"/>.</summary>
    public const string SentFolder = "sent";

    /// <summary>Ergebnis bei <c>--wait</c>.</summary>
    public const int Held = 5, Rejected = 6;

    /// <summary>So lang darf ein Betreff auf dem Server sein.</summary>
    private const int MaxSubject = 200;

    private const int Chunk = 16 * 1024 * 1024, SmallestChunk = 1024 * 1024;

    /// <summary>So oft darf dasselbe Stück beschädigt ankommen.</summary>
    private const int Tries = 4;

    /// <summary>So lange wartet der Befehl darauf, dass eine einzeln genannte Datei fertig wird.</summary>
    private static readonly TimeSpan LongestSettling = TimeSpan.FromMinutes(10);

    /// <summary>Führt den Befehl aus und liefert den Rückgabewert.</summary>
    public async Task<int> RunAsync(SendOptions options, CancellationToken ct = default)
    {
        var isFolder = Directory.Exists(options.Source);
        var source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Source));
        if (!isFolder && !File.Exists(source)) throw new ConfigurationException($"Die Datei oder den Ordner {source} gibt es nicht.");
        if (isFolder && options.VendorSha256 is not null) throw new UsageException("--sha256 gilt für eine einzelne Datei.");
        var home = isFolder ? source : Path.GetDirectoryName(source)!;
        // Zwei geplante Läufe dürfen sich nicht überholen, sonst käme alles doppelt an.
        using var turn = options.Then == AfterSending.Keep ? null : FolderTurn.Take(home, "send");
        if (turn is null && options.Then != AfterSending.Keep)
        {
            output.WriteLine($"Ein anderer Lauf von windfang send ist in {home} noch nicht fertig.");
            return 0;
        }

        var files = await RestingAsync(isFolder ? null : source, home, options.Settle, ct);
        if (files.Count == 0)
        {
            output.WriteLine("Nichts abzugeben.");
            return 0;
        }

        await server.CheckAsync(ct);
        var route = await server.RouteAsync(options.Route, "send", ct);
        if (route.State is "paused") throw new ConfigurationException($"Die Strecke „{route.Name}“ ist angehalten und nimmt gerade nichts an.");
        // Was allein schon zu groß ist, passt in keine Sendung. Es darf den Rest nicht aufhalten, sonst bliebe ein Ordner für immer liegen
        var tooLarge = files.Where(f => f.Length > route.MaxBytes).ToList();
        foreach (var file in tooLarge) warnings.WriteLine($"{Path.GetFileName(file.Path)} ({ConsoleText.Size(file.Length)}) ist zu groß und wird nicht abgegeben: Die Strecke „{route.Name}“ nimmt höchstens {ConsoleText.Size(route.MaxBytes!.Value)} je Sendung an.");
        files = [.. files.Except(tooLarge)];
        if (files.Count == 0) return 1;
        var subject = options.Subject ?? (isFolder && files.Count > 1 ? Path.GetFileName(source) : Path.GetFileName(files[0].Path));
        var parts = Split(files, route.MaxBytes ?? long.MaxValue);
        if (parts.Count > 1) output.WriteLine($"{ConsoleText.Amount(files.Count, files.Sum(f => f.Length))} passen nicht in eine Sendung (höchstens {ShipmentService.MaxFiles} Dateien{(route.MaxBytes is { } max ? $" und {ConsoleText.Size(max)}" : "")}, und jeder Name nur einmal). Es werden {parts.Count}.");
        var done = new List<RemoteShipment>();
        foreach (var part in parts)
        {
            try
            {
                var shipment = await HandInAsync(route, parts.Count == 1 ? subject : Numbered(subject, done.Count + 1, parts.Count), part, options, ct);
                done.Add(shipment);
                output.WriteLine($"Abgegeben: {shipment.Number}, {ConsoleText.Amount(part.Count, part.Sum(f => f.Length))}, Strecke „{route.Name}“.");
                TidyUp(part, home, shipment.Number, options.Then); // gleich, damit nach einer Störung nur der Rest noch einmal kommt
            }
            catch when (done.Count > 0 && done.Count < parts.Count)
            {
                warnings.WriteLine($"Von {parts.Count} Sendungen {(done.Count == 1 ? "ist 1" : $"sind {done.Count}")} abgegeben: {string.Join(", ", done.Select(s => s.Number))}. Der Rest liegt noch in {home}.");
                throw;
            }
        }
        var (since, result) = (Stopwatch.StartNew(), tooLarge.Count > 0 ? 1 : 0);
        if (options.Wait is not { } wait) return result;
        foreach (var shipment in done) result = Math.Max(result, await WaitAsync(shipment, wait, since, ct)); // bei mehreren zählt das Ernsteste
        return result;
    }

    /// <summary>
    /// Verteilt die Dateien, jede in die erste Sendung, in die sie passt: Eine fasst <see cref="ShipmentService.MaxFiles"/> Dateien und so viel, wie die Strecke erlaubt, und Namen, die sich nur
    /// in Groß- und Kleinschreibung unterscheiden, vertragen sich nicht, weil sie unter Windows dieselbe Datei wären.
    /// </summary>
    private static List<List<LocalFile>> Split(IReadOnlyList<LocalFile> files, long maxBytes)
    {
        var parts = new List<Part>();
        foreach (var file in files)
        {
            var name = NameKey.Of(Path.GetFileName(file.Path));
            var part = parts.FirstOrDefault(p => p.Files.Count < ShipmentService.MaxFiles && p.Bytes <= maxBytes - file.Length && !p.Names.Contains(name));
            if (part is null) parts.Add(part = new Part());
            part.Files.Add(file);
            part.Names.Add(name);
            part.Bytes += file.Length;
        }
        return [.. parts.Select(p => p.Files)];
    }

    /// <summary>Was in eine Sendung kommt.</summary>
    private sealed class Part
    {
        public List<LocalFile> Files { get; } = [];
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        public long Bytes { get; set; }
    }

    /// <summary>„Messwerte (2/3)“; der Betreff bleibt dabei so kurz, wie der Server ihn annimmt.</summary>
    private static string Numbered(string subject, int number, int count)
    {
        var suffix = $" ({number}/{count})";
        return (subject.Length + suffix.Length <= MaxSubject ? subject : subject[..(MaxSubject - suffix.Length)]) + suffix;
    }

    /// <summary>Eine Sendung: anlegen, hochladen, vergleichen, abschicken. Scheitert etwas, bleibt auf dem Server nichts davon.</summary>
    private async Task<RemoteShipment> HandInAsync(RemoteRoute route, string subject, IReadOnlyList<LocalFile> files, SendOptions options, CancellationToken ct)
    {
        var shipment = RemoteShipment.Of(await server.RetryAsync(() => server.PostAsync("shipments", new { routeId = route.Id, subject, purpose = options.Reason }, ct), ct));
        try
        {
            var sent = new List<string>();
            foreach (var file in files) sent.Add(await UploadAsync(shipment, sent.Count + 1, file, options.VendorSha256, ct));
            return await SubmitAsync(shipment, sent, ct);
        }
        catch
        {
            await DiscardAsync(shipment);
            throw;
        }
    }

    /// <summary>Dateien, an denen niemand mehr schreibt. Was sich noch ändert, bleibt für den nächsten Lauf liegen; eine einzeln genannte Datei wird abgewartet.</summary>
    private async Task<IReadOnlyList<LocalFile>> RestingAsync(string? single, string folder, TimeSpan settle, CancellationToken ct)
    {
        var known = new Dictionary<string, (LocalFile File, long Since)>(StringComparer.Ordinal);
        var clock = Stopwatch.StartNew();
        while (true)
        {
            var now = Find(single, folder);
            foreach (var gone in known.Keys.Except(now.Select(f => f.Path)).ToList()) known.Remove(gone);
            foreach (var file in now)
            {
                if (!known.TryGetValue(file.Path, out var before) || before.File != file) known[file.Path] = (file, clock.ElapsedMilliseconds);
            }
            var resting = known.Values.Where(k => clock.ElapsedMilliseconds - k.Since >= settle.TotalMilliseconds && IsFree(k.File.Path)).Select(k => k.File).ToList();
            if (resting.Count == known.Count) return Sorted(resting);
            // Ein Ordner wartet kurz auf Nachzügler, damit zusammen bleibt, was zusammen kam.
            if (clock.Elapsed > (single is null ? settle * 6 : LongestSettling + settle))
            {
                if (single is not null) throw new ConfigurationException($"In {single} wird noch geschrieben.");
                foreach (var busy in known.Keys.Except(resting.Select(f => f.Path)).Order(StringComparer.Ordinal)) output.WriteLine($"Wird noch geschrieben, kommt beim nächsten Lauf dran: {Path.GetFileName(busy)}");
                return Sorted(resting);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(settle.TotalMilliseconds / 5, 50, 1000)), ct);
        }

        static IReadOnlyList<LocalFile> Sorted(IEnumerable<LocalFile> files) => [.. files.OrderBy(f => f.Path, StringComparer.Ordinal)];
    }

    /// <summary>Dateien unmittelbar im Ordner. Unfertiges, Verstecktes und Verweise zählen nicht: Ein Verweis könnte auf etwas zeigen, das der Einlieferer selbst nicht lesen darf.</summary>
    private static List<LocalFile> Find(string? single, string folder)
    {
        if (single is not null)
        {
            var info = new FileInfo(single);
            if (info.LinkTarget is not null) throw new ConfigurationException($"{single} ist ein Verweis. Bitte die Datei selbst nennen.");
            return info.Exists ? [new LocalFile(info.FullName, info.Length, info.LastWriteTimeUtc)] : throw new ConfigurationException($"Die Datei {single} gibt es nicht mehr.");
        }
        return
        [
            .. new DirectoryInfo(folder).EnumerateFiles().Where(f => !IsUnfinished(f.Name) && f.Name[0] != '.' && (f.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0 && f.LinkTarget is null)
                .Select(f => new LocalFile(f.FullName, f.Length, f.LastWriteTimeUtc)),
        ];
    }

    /// <summary>Endungen, unter denen Programme halbe Dateien ablegen: wir selbst und viele andere, WinSCP, Browser.</summary>
    internal static bool IsUnfinished(string name) => Path.GetExtension(name).ToLowerInvariant() is ".part" or ".filepart" or ".partial" or ".crdownload";

    private static bool IsFree(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (IOException)
        {
            return false; // unter Windows hält sie noch jemand offen
        }
    }

    /// <summary>Lädt eine Datei hoch und liefert die Prüfsumme dessen, was hier gelesen wurde.</summary>
    private async Task<string> UploadAsync(RemoteShipment shipment, int position, LocalFile file, string? vendorSha256, CancellationToken ct)
    {
        var name = Path.GetFileName(file.Path);
        await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous);
        if (stream.Length != file.Length) throw Changed(name);
        var again = false;
        var remote = await server.RetryAsync(async () =>
        {
            // Ging beim letzten Versuch nur die Antwort verloren, gibt es die Datei schon.
            if (again && (await server.ShipmentAsync(shipment.Id, ct)).Files.FirstOrDefault(f => f.Position == position) is { } there) return there;
            again = true;
            return (await server.PostAsync($"shipments/{shipment.Id}/files", new { name, size = file.Length, vendorSha256 }, ct)).Deserialize<RemoteFile>(WindfangJson.Column)!;
        }, ct);
        if (remote.Position != position) throw new ConfigurationException($"Am Entwurf {shipment.Number} arbeitet noch jemand. Nichts abgegeben.");
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var (buffer, hashed, offset, first) = (new byte[(int)Math.Min(Chunk, Math.Max(1, file.Length))], 0L, 0L, remote.Sha256 is null); // eine leere Datei ist mit der Ankündigung schon vollständig
        var (since, attempt, damaged, size) = (Stopwatch.StartNew(), 0, 0, buffer.Length);
        while (offset < file.Length || first)
        {
            var length = (int)Math.Min(size, file.Length - offset);
            stream.Position = offset;
            if (await stream.ReadAtLeastAsync(buffer.AsMemory(0, length), length, throwOnEndOfStream: false, ct) != length) throw Changed(name);
            var chunk = buffer.AsMemory(0, length);
            // Nach einer Störung kommt ein Teil noch einmal; in die Prüfsumme der ganzen Datei gehört jedes Byte einmal.
            if (offset + length > hashed && offset <= hashed)
            {
                whole.AppendData(chunk.Span[(int)(hashed - offset)..]);
                hashed = offset + length;
            }
            try
            {
                var received = await server.AppendAsync(shipment.Id, position, offset, chunk, ct);
                if (received > offset || file.Length == 0) (since, attempt, damaged) = (Stopwatch.StartNew(), 0, 0);
                else if (++damaged >= Tries) throw new ConfigurationException($"Der Server nimmt {name} nicht weiter an.");
                (offset, first) = (Within(received), false);
            }
            catch (RemoteException ex) when (ex.Code == Core.Vault.VaultErrors.OffsetMismatch.Code && ++damaged < Tries && ex.Args.TryGetValue("expected", out var expected) && expected.TryGetInt64(out var next))
            {
                offset = Within(next);
                first = offset == 0;
            }
            catch (RemoteException ex) when (ex.Code == Core.Vault.VaultErrors.ChunkCorrupt.Code && ++damaged < Tries)
            {
                // unterwegs beschädigt: dasselbe Stück noch einmal
            }
            catch (RemoteException ex) when (ex.Status == System.Net.HttpStatusCode.RequestEntityTooLarge && ex.Code != Core.Vault.VaultErrors.TooMuch.Code && size > SmallestChunk)
            {
                size = Math.Max(SmallestChunk, size / 2); // der Server oder ein Proxy davor nimmt nur kleinere Stücke
            }
            catch (Exception ex) when (RemoteServer.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                do
                {
                    if (!await server.PauseAsync(ex, attempt++, since, ct: ct)) throw;
                }
                while (!await TryResumeAsync());
            }
        }
        var info = new FileInfo(file.Path);
        if (!info.Exists || info.Length != file.Length || info.LastWriteTimeUtc != file.WrittenAt) throw Changed(name);
        return Convert.ToHexStringLower(whole.GetHashAndReset());

        long Within(long position) => position >= 0 && position <= file.Length && position <= hashed ? position : throw new ConfigurationException($"Der Server nennt für {name} eine Stelle, die es nicht gibt.");

        async Task<bool> TryResumeAsync()
        {
            try
            {
                offset = Within(await server.ReceivedAsync(shipment.Id, position, ct));
                first = file.Length == 0;
                return true;
            }
            catch (Exception ex) when (RemoteServer.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    /// <summary>Vergleicht, was der Server hat, mit dem Gelesenen und schickt ab. Geht dabei die Antwort verloren, sagt der Zustand, ob es geklappt hat.</summary>
    private async Task<RemoteShipment> SubmitAsync(RemoteShipment shipment, IReadOnlyList<string> sent, CancellationToken ct)
    {
        var stored = await server.RetryAsync(() => server.ShipmentAsync(shipment.Id, ct), ct);
        if (!stored.Files.OrderBy(f => f.Position).Select(f => f.Sha256?.ToLowerInvariant()).SequenceEqual(sent))
        {
            throw new ConfigurationException($"Was der Server gespeichert hat, ist nicht das, was hier gelesen wurde. Nichts abgegeben.");
        }
        return await server.RetryAsync(async () =>
        {
            var now = await server.ShipmentAsync(shipment.Id, ct);
            if (now.State != "draft") return now;
            await server.PostAsync($"shipments/{shipment.Id}/submit", null, ct);
            return await server.ShipmentAsync(shipment.Id, ct);
        }, ct);
    }

    /// <summary>Räumt einen halben Entwurf weg, soweit es noch geht; sonst verfällt er nach ein paar Tagen von selbst. Was schon abgeschickt ist, lässt der Server nicht löschen.</summary>
    private async Task DiscardAsync(RemoteShipment shipment)
    {
        try
        {
            await server.DeleteAsync($"shipments/{shipment.Id}", CancellationToken.None);
        }
        catch (Exception ex) when (ex is RemoteException or HttpRequestException or IOException or TimeoutException)
        {
            // der eigentliche Fehler zählt
        }
    }

    private async Task<int> WaitAsync(RemoteShipment shipment, TimeSpan wait, Stopwatch since, CancellationToken ct)
    {
        var said = "";
        for (var pause = 1.0; ; pause = Math.Min(15, pause * 1.5))
        {
            shipment = await server.RetryAsync(() => server.ShipmentAsync(shipment.Id, ct), ct);
            if (shipment.State != said) output.WriteLine($"{shipment.Number}: {StateOf(shipment)}");
            said = shipment.State;
            switch (shipment.State)
            {
                case "available" or "collected": return 0;
                case "held": return Held;
                case "rejected" or "declined" or "recalled" or "expired": return Rejected;
            }
            if (since.Elapsed > wait)
            {
                warnings.WriteLine($"{shipment.Number} ist nach {wait.TotalMinutes:0} Minuten noch nicht entschieden. Sie ist abgegeben; der Server arbeitet weiter daran.");
                return 1;
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(pause, Math.Max(0.1, (wait - since.Elapsed).TotalSeconds + 0.1))), ct);
        }
    }

    private string StateOf(RemoteShipment shipment)
    {
        var state = shipment.State switch
        {
            "checking" => "wird geprüft",
            "awaitingApproval" => "wartet auf Freigabe",
            "available" => "liegt bereit",
            "collected" => "ist abgeholt",
            "held" => "ist angehalten",
            "rejected" => "ist gesperrt",
            "declined" => "ist abgelehnt",
            "recalled" => "ist zurückgezogen",
            "expired" => "ist abgelaufen",
            var other => other,
        };
        if (shipment.StateReason is not { } reason) return state + ".";
        var why = texts.Has(reason.Key) ? Core.Operations.TextArgs.Get(texts, "de", reason.Key, reason.Args) : "";
        return string.Join(" ", new[] { state + (why.Length > 0 || reason.Comment is { Length: > 0 } ? ":" : "."), why, reason.Comment is { Length: > 0 } comment ? $"„{ConsoleText.Clean(comment)}“" : "" }.Where(p => p.Length > 0));
    }

    private void TidyUp(IReadOnlyList<LocalFile> files, string home, string number, AfterSending then)
    {
        if (then == AfterSending.Keep) return;
        // Die Nummer kommt vom Server und wird zu einem Ordner
        var folder = Path.Combine(home, SentFolder, LocalName.IsUsable(number) ? number : throw new ConfigurationException("Der Server nennt eine unbrauchbare Nummer; die Dateien bleiben liegen."));
        if (then == AfterSending.Move) Directory.CreateDirectory(folder);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file.Path);
            try
            {
                var info = new FileInfo(file.Path);
                if (info.Length != file.Length || info.LastWriteTimeUtc != file.WrittenAt) warnings.WriteLine($"{name} hat sich nach dem Abgeben geändert und bleibt deshalb liegen.");
                else if (then == AfterSending.Move) File.Move(file.Path, Path.Combine(folder, name));
                else File.Delete(file.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new ConfigurationException($"{number} ist abgegeben, aber {name} ließ sich nicht {(then == AfterSending.Move ? "verschieben" : "löschen")}: {ex.Message} Von Hand aufräumen, sonst kommt die Datei beim nächsten Lauf noch einmal.");
            }
        }
    }

    private static ConfigurationException Changed(string name) => new($"{name} hat sich beim Hochladen geändert. Nichts abgegeben; bitte noch einmal.");

    /// <summary>Datei, wie sie beim ersten Hinsehen war.</summary>
    private sealed record LocalFile(string Path, long Length, DateTime WrittenAt);
}
