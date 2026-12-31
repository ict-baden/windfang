// SPDX-License-Identifier: MIT
using System.Reflection;
using IctBaden.Inspection.Scanners;
using Windfang.Core.Data;

namespace Windfang.Core;

/// <summary>
/// Konfiguration, die vor der Datenbank bekannt sein muss: Datei <c>windfang.json</c>, Umgebung <c>WINDFANG_…</c>, Befehlszeile
/// (steigender Vorrang). Alles andere steht als Einstellung in der Datenbank (<see cref="Operations.ISettings"/>).
/// </summary>
public sealed record WindfangOptions
{
    /// <summary>Datenordner (vollständiger Pfad).</summary>
    public required string DataFolder { get; init; }

    /// <summary>Adressen der Verwaltung (Oberfläche und API). Vorgabe ist nur der eigene Rechner.</summary>
    public IReadOnlyList<string> Urls { get; init; } = [DefaultUrl];

    /// <summary>Adressen der Büroseite. Unverschlüsselt geht nur der eigene Rechner; leer = geschlossen.</summary>
    public IReadOnlyList<string> OfficeUrls { get; init; } = [DefaultOfficeUrl];

    /// <summary>Adressen der Anlagenseite. Unverschlüsselt geht nur der eigene Rechner; leer = geschlossen.</summary>
    public IReadOnlyList<string> PlantUrls { get; init; } = [DefaultPlantUrl];

    /// <summary>Eigenes Zertifikat der Büroseite; ohne es stellt der Server selbst eines aus.</summary>
    public HttpsOptions OfficeHttps { get; init; } = new();

    /// <summary>Eigenes Zertifikat der Anlagenseite; ohne es stellt der Server selbst eines aus.</summary>
    public HttpsOptions PlantHttps { get; init; } = new();

    /// <summary>
    /// Namen und Adressen, unter denen Büro und Anlage den Server erreichen und für die er selbst ein Zertifikat ausstellt. Leer = der Verwalter trägt sie im Browser ein.
    /// </summary>
    public IReadOnlyList<string> AccessNames { get; init; } = [];

    /// <summary>Datenbank.</summary>
    public DatabaseOptions Database { get; init; } = new();

    /// <summary>HTTPS-Zertifikat der Verwaltung.</summary>
    public HttpsOptions Https { get; init; } = new();

    /// <summary>
    /// Adressen von Reverse-Proxys, deren <c>X-Forwarded-*</c>-Köpfen der Server glaubt. Ein Netz ist möglich, aber nur, wenn darin keine
    /// Benutzer oder API-Zugänge sitzen: Jeder Rechner darin könnte seine Adresse frei angeben.
    /// </summary>
    public IReadOnlyList<string> TrustedProxies { get; init; } = [];

    /// <summary>So viele Reverse-Proxys stehen hintereinander; nur so viele Stufen von <c>X-Forwarded-For</c> gelten.</summary>
    public int ProxyHops { get; init; } = 1;

    /// <summary>
    /// Weitere Namen, unter denen Browser und API-Zugänge den Server ansprechen (<c>schleuse.example.com</c>, <c>*.example.com</c>). Ohne
    /// Eintrag gelten IP-Adressen, <c>localhost</c>, der Rechnername und die öffentliche Adresse aus den Einstellungen.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    /// <summary>Protokoll.</summary>
    public LogOptions Log { get; init; } = new();

    /// <summary>Unbeaufsichtigte Einrichtung.</summary>
    public SetupOptions Setup { get; init; } = new();

    /// <summary><c>/metrics</c> anbieten.</summary>
    public bool Metrics { get; init; } = true;

    /// <summary>Größte Anfrage in MiB. Dateien kommen in Stücken, die darunter bleiben.</summary>
    public int MaxRequestMegabytes { get; init; } = 64;

    /// <summary>
    /// Ordner des Tresors, wenn er nicht im Datenordner liegen soll (große Festplatte). Relative Pfade gelten ab dem Datenordner. Mehrere
    /// Knoten brauchen denselben Ordner.
    /// </summary>
    public string VaultFolder { get; init; } = "tresor";

    /// <summary>
    /// Ordner, in dem die Prüfung große Archive auspackt, verschlüsselt und nur solange sie läuft. Relative Pfade gelten ab dem Datenordner. Auf einem eigenen Laufwerk kann ein riesiges Archiv der
    /// Datenbank und dem Tresor keinen Platz nehmen.
    /// </summary>
    public string InspectionFolder { get; init; } = "tmp/pruefung";

    /// <summary>
    /// Virenscanner über die Befehlszeile, nach Namen; das Format beschreibt docs/scanners.md. Sie stehen nur in der Datei <c>windfang.json</c> auf dem Server: Wer sie im Browser
    /// ändern könnte, könnte dort Programme starten.
    /// </summary>
    public IReadOnlyDictionary<string, CommandProfile> ScannerCommands { get; init; } = new Dictionary<string, CommandProfile>();

    /// <summary>Demobetrieb: Beispieldaten, eigener Ordner in Temp.</summary>
    public bool Demo { get; init; }

    /// <summary>Sprache der Beispieldaten, eine aus <see cref="ProductInfo.Languages"/>.</summary>
    public string DemoLanguage { get; init; } = "en";

    /// <summary>Hauptschlüssel für Geheimnisse (Base64, 32 Byte); sonst Datei <c>schluessel</c> im Datenordner.</summary>
    public string? MasterKey { get; init; }

    /// <summary>Kosten des Kennwort-Hashs (PBKDF2-SHA512). Nur für Tests kleiner als die Vorgabe.</summary>
    public int PasswordIterations { get; init; } = Security.PasswordHasher.DefaultIterations;

    /// <summary>Vorgabeadresse.</summary>
    public const string DefaultUrl = "http://127.0.0.1:9340";

    /// <summary>Vorgabeadresse der Büroseite.</summary>
    public const string DefaultOfficeUrl = "https://*:9341";

    /// <summary>Vorgabeadresse der Anlagenseite.</summary>
    public const string DefaultPlantUrl = "https://*:9342";

    /// <summary>Adressen einer Seite.</summary>
    public IReadOnlyList<string> UrlsOf(Security.Side side) => side switch { Security.Side.Office => OfficeUrls, Security.Side.Plant => PlantUrls, _ => Urls };

    /// <summary>Eingetragenes Zertifikat einer Seite.</summary>
    public HttpsOptions HttpsOf(Security.Side side) => side switch { Security.Side.Office => OfficeHttps, Security.Side.Plant => PlantHttps, _ => Https };

    /// <summary>Mindestens eine Seite benutzt HTTPS mit einem Zertifikat, das der Server selbst ausstellt.</summary>
    public bool IssuesCertificate => new[] { Security.Side.Office, Security.Side.Plant }.Any(s => string.IsNullOrWhiteSpace(HttpsOf(s).Certificate) && UrlsOf(s).Any(u => u.StartsWith("https:", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Die Verwaltung hört nur auf dem eigenen Rechner.</summary>
    public bool LoopbackOnly => Urls.All(IsLoopback);

    /// <summary>Die Adresse ist nur auf dem eigenen Rechner erreichbar.</summary>
    public static bool IsLoopback(string url) => Uri.TryCreate(url.Replace("*", "0.0.0.0").Replace("+", "0.0.0.0"), UriKind.Absolute, out var uri) && uri.IsLoopback;

    /// <summary>
    /// Wirft <see cref="IOException"/>, wenn der Server dorthin keine Verbindung aufbauen darf: Die Demo spricht nur mit dem eigenen Rechner, auch wenn jemand Mailserver, Webhook oder
    /// Anmeldedienst einträgt. Vor jeder ausgehenden Verbindung aufrufen.
    /// </summary>
    internal void RequireReachable(string host)
    {
        if (Demo && !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && !(System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address))) throw new IOException("Die Demo verbindet sich nur mit dem eigenen Rechner.");
    }
}

/// <summary>Angaben zur Datenbank.</summary>
public sealed record DatabaseOptions
{
    /// <summary>Art der Datenbank.</summary>
    public DatabaseKind Kind { get; init; } = DatabaseKind.Sqlite;

    /// <summary>Verbindungszeichenfolge für PostgreSQL (Npgsql). Bei SQLite leer.</summary>
    public string? ConnectionString { get; init; }

    /// <summary>Dateiname der SQLite-Datenbank im Datenordner.</summary>
    public const string SqliteFileName = "windfang.db";
}

/// <summary>Angaben zum Zertifikat: PFX mit Kennwort oder PEM mit Schlüsseldatei. Relative Pfade gelten ab dem Datenordner.</summary>
public sealed record HttpsOptions
{
    /// <summary>PFX- oder PEM-Datei (bei PEM samt Zwischenzertifikaten).</summary>
    public string? Certificate { get; init; }

    /// <summary>Schlüsseldatei zu einem PEM-Zertifikat; leer, wenn der Schlüssel in derselben Datei steht.</summary>
    public string? Key { get; init; }

    /// <summary>Kennwort der PFX- oder Schlüsseldatei.</summary>
    public string? Password { get; init; }

    /// <summary>Browser anweisen, diesen Rechnernamen ein halbes Jahr lang nur noch verschlüsselt anzusprechen (HSTS).</summary>
    public bool Hsts { get; init; } = true;
}

/// <summary>Angaben zum Protokoll.</summary>
public sealed record LogOptions
{
    /// <summary>Kleinste Stufe: trace, debug, information, warning, error.</summary>
    public string Level { get; init; } = "information";

    /// <summary>Protokolldateien im Datenordner schreiben.</summary>
    public bool File { get; init; } = true;

    /// <summary>Tage, die Protokolldateien bleiben.</summary>
    public int RetainDays { get; init; } = 30;

    /// <summary>Größte Protokolldatei in MiB, danach beginnt eine neue.</summary>
    public int MaxFileMegabytes { get; init; } = 20;

    /// <summary>Warnungen und Fehler zusätzlich ins Windows-Ereignisprotokoll (nur unter Windows).</summary>
    public bool EventLog { get; init; }
}

/// <summary>Einrichtung ohne Browser: legt beim ersten Start das Administratorkonto an.</summary>
public sealed record SetupOptions
{
    /// <summary>Fester Einrichtungscode statt eines zufälligen (Verteilung auf mehrere Knoten).</summary>
    public string? Code { get; init; }

    /// <summary>Benutzername des ersten Administrators.</summary>
    public string? AdminUser { get; init; }

    /// <summary>Kennwort des ersten Administrators; muss bei der ersten Anmeldung geändert werden.</summary>
    public string? AdminPassword { get; init; }

    /// <summary>Datei, in der das Kennwort steht (z. B. ein eingehängtes Geheimnis des Containers).</summary>
    public string? AdminPasswordFile { get; init; }

    /// <summary>Name der Installation.</summary>
    public string? InstanceName { get; init; }
}

/// <summary>Feste Angaben zum Produkt.</summary>
public static class ProductInfo
{
    /// <summary>Produktname.</summary>
    public const string Name = "Windfang";

    /// <summary>Name des Windows-Dienstes und der systemd-Einheit; unter Windows zugleich der Name seines Kontos.</summary>
    public const string ServiceName = "ictbaden-windfang";

    /// <summary>Stand der API; steigt nur bei unverträglichen Änderungen.</summary>
    public const int ApiVersion = 1;

    /// <summary>Version ohne Bauangaben.</summary>
    public static string Version { get; } = Informational().Split('+')[0];

    /// <summary>Commit, aus dem gebaut wurde, falls bekannt.</summary>
    public static string? Commit { get; } = Informational().Split('+') is [_, { Length: > 0 } commit, ..] ? commit[..Math.Min(commit.Length, 12)] : null;

    /// <summary>Sprachen der Oberfläche.</summary>
    public static IReadOnlyList<string> Languages { get; } = ["en", "de", "es", "fr", "zh-Hans"];

    /// <summary>Passende unterstützte Sprache zu einer Kennung wie <c>de-AT</c> oder <c>zh-CN</c>.</summary>
    public static string? MatchLanguage(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var exact = Languages.FirstOrDefault(l => l.Equals(tag, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;
        var main = tag.Split('-', '_')[0];
        return Languages.FirstOrDefault(l => l.Split('-')[0].Equals(main, StringComparison.OrdinalIgnoreCase));
    }

    private static string Informational() =>
        typeof(ProductInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
}

/// <summary>Dieser Serverprozess in einem Verbund von Knoten.</summary>
public sealed class NodeInfo(TimeProvider time)
{
    /// <summary>Kennung: Rechnername und Zufallsteil, je Start neu.</summary>
    public string Id { get; } = $"{Environment.MachineName}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3))}";

    /// <summary>Startzeit.</summary>
    public DateTimeOffset StartedAt { get; } = time.GetUtcNow();
}
