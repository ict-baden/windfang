// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>
/// Kennwort-Hash mit PBKDF2-SHA512 und Salz je Konto; die Kosten stehen im Hash (<c>pbkdf2-sha512$Runden$Salz$Hash</c>).
/// Höchstens die halbe Zahl der Kerne rechnet gleichzeitig, damit viele Anmeldeversuche den Server nicht lahmlegen.
/// </summary>
public sealed class PasswordHasher
{
    /// <summary>Runden nach heutiger Empfehlung für SHA-512.</summary>
    public const int DefaultIterations = 220_000;

    private const string Scheme = "pbkdf2-sha512";
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private readonly SemaphoreSlim _gate = new(Math.Max(1, Environment.ProcessorCount / 2));
    private readonly int _iterations;
    private readonly string _decoy;

    /// <summary>Hasher mit der angegebenen Rundenzahl.</summary>
    public PasswordHasher(int iterations = DefaultIterations)
    {
        _iterations = iterations;
        _decoy = Create(Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)));
    }

    /// <summary>Neuer Hash.</summary>
    public async Task<string> HashAsync(string password, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Task.Run(() => Create(password), ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Prüft ein Kennwort. Ohne Hash (Konto unbekannt oder ohne Kennwort) wird genauso lange gerechnet und <c>false</c> geliefert.
    /// </summary>
    public async Task<bool> VerifyAsync(string? hash, string password, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Auch bei einem Kennwort mit ungültigen Zeichen gleich lange rechnen; passen kann es zu keinem Konto.
            var readable = IsReadable(password);
            return await Task.Run(() => Matches(hash ?? _decoy, readable ? password : "") && hash is not null && readable, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Alle Zeichen sind gültiges Unicode. Mit einzelnen Ersatzzeichen oder Nicht-Zeichen (U+FFFE) lässt sich kein Hash bilden.</summary>
    public static bool IsReadable(string password)
    {
        try
        {
            _ = password.Normalize(NormalizationForm.FormKC);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Der Hash wurde mit anderen Kosten erzeugt und sollte bei der nächsten Anmeldung erneuert werden.</summary>
    public bool NeedsRehash(string hash) => hash.Split('$') is not [Scheme, var rounds, _, _] || rounds != _iterations.ToString(CultureInfo.InvariantCulture);

    private string Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Derive(password, salt, _iterations, HashSize);
        return string.Create(CultureInfo.InvariantCulture, $"{Scheme}${_iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    private static bool Matches(string stored, string password)
    {
        if (stored.Split('$') is not [Scheme, var rounds, var saltText, var hashText]
            || !int.TryParse(rounds, NumberStyles.None, CultureInfo.InvariantCulture, out var iterations) || iterations is < 1 or > 100_000_000)
        {
            return false;
        }
        var expected = Convert.FromBase64String(hashText);
        return CryptographicOperations.FixedTimeEquals(expected, Derive(password, Convert.FromBase64String(saltText), iterations, expected.Length));
    }

    private static byte[] Derive(string password, byte[] salt, int iterations, int length) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC)), salt, iterations, HashAlgorithmName.SHA512, length);
}

/// <summary>Regeln für Kennwörter eigener Konten (Einstellung <c>security.passwords</c>).</summary>
public sealed record PasswordSettings
{
    /// <summary>Mindestlänge.</summary>
    public int MinLength { get; init; } = 12;

    /// <summary>Groß- und Kleinbuchstaben verlangen.</summary>
    public bool RequireMixedCase { get; init; }

    /// <summary>Ziffer verlangen.</summary>
    public bool RequireDigit { get; init; }

    /// <summary>Sonderzeichen verlangen.</summary>
    public bool RequireSymbol { get; init; }

    /// <summary>Benutzername darf nicht enthalten sein.</summary>
    public bool ForbidUserName { get; init; } = true;

    /// <summary>Verbreitete Kennwörter ablehnen.</summary>
    public bool ForbidCommon { get; init; } = true;

    /// <summary>So viele frühere Kennwörter dürfen nicht wiederkehren (0 = aus).</summary>
    public int HistoryCount { get; init; }

    /// <summary>Gültigkeit in Tagen (0 = unbegrenzt).</summary>
    public int MaxAgeDays { get; init; }

    /// <summary>Nach so vielen Fehlversuchen von einer Adresse muss diese warten (0 = aus).</summary>
    public int LockAfterFailures { get; init; } = 10;

    /// <summary>Wartezeit in Minuten. 0 sperrt stattdessen das Konto für alle Adressen, bis ein Verwalter das aufhebt.</summary>
    public int LockMinutes { get; init; } = 15;

    /// <summary>Sperre nach so vielen Tagen ohne Anmeldung (0 = aus).</summary>
    public int InactiveLockDays { get; init; }

    /// <summary>Teil, den die Oberfläche beim Kennwortwechsel braucht.</summary>
    public PasswordPolicyView ToPolicy() => new(MinLength, RequireMixedCase, RequireDigit, RequireSymbol, ForbidUserName, ForbidCommon, HistoryCount, MaxAgeDays);
}

/// <summary>Kennwortregeln für die Oberfläche.</summary>
public sealed record PasswordPolicyView(int MinLength, bool RequireMixedCase, bool RequireDigit, bool RequireSymbol, bool ForbidUserName, bool ForbidCommon, int HistoryCount, int MaxAgeDays);

/// <summary>Prüft Kennwörter gegen die Regeln.</summary>
internal sealed class PasswordRules(PasswordHasher hasher)
{
    /// <summary>Obergrenze, damit niemand mit riesigen Kennwörtern Rechenzeit verbraucht.</summary>
    public const int MaxLength = 256;

    private static readonly HashSet<string> Common = LoadCommon();

    /// <summary>Meldet alle Verstöße am Feld <paramref name="field"/>.</summary>
    public static void Check(Validation validation, string field, string? password, string userName, PasswordSettings rules)
    {
        if (string.IsNullOrEmpty(password))
        {
            validation.Add(field, "security.password.required");
            return;
        }
        if (!PasswordHasher.IsReadable(password))
        {
            validation.Add(field, "security.password.unreadable");
            return;
        }
        var length = new StringInfo(password).LengthInTextElements;
        if (length < rules.MinLength) validation.Add(field, "security.password.tooShort", ("min", rules.MinLength));
        if (password.Length > MaxLength) validation.Add(field, "security.password.tooLong", ("max", MaxLength));
        if (rules.RequireMixedCase)
        {
            if (!password.Any(char.IsUpper)) validation.Add(field, "security.password.needsUpper");
            if (!password.Any(char.IsLower)) validation.Add(field, "security.password.needsLower");
        }
        if (rules.RequireDigit && !password.Any(char.IsDigit)) validation.Add(field, "security.password.needsDigit");
        if (rules.RequireSymbol && password.All(char.IsLetterOrDigit)) validation.Add(field, "security.password.needsSymbol");
        var key = NameKey.Fold(password);
        var name = NameKey.Of(userName);
        if (rules.ForbidUserName && name.Length >= 3 && key.Contains(name, StringComparison.Ordinal)) validation.Add(field, "security.password.containsUserName");
        if (rules.ForbidCommon && IsCommon(key)) validation.Add(field, "security.password.common");
    }

    /// <summary>Das Kennwort ist eines der letzten <paramref name="count"/> des Kontos (das jetzige zählt mit).</summary>
    public async Task<bool> WasUsedAsync(DbSession session, string userId, string password, int count)
    {
        if (count <= 0) return false;
        var hashes = await session.QueryAsync<string>(
            "SELECT password_hash FROM security_password_history WHERE user_id = @userId ORDER BY created_at DESC LIMIT @count", new { userId, count });
        foreach (var hash in hashes)
        {
            if (await hasher.VerifyAsync(hash, password, session.Ct)) return true;
        }
        return false;
    }

    /// <summary>Verbreitet, auch mit angehängten Ziffern und Zeichen, oder nur ein Muster (Wiederholung, Zahlen- oder Tastaturfolge).</summary>
    private static bool IsCommon(string key)
    {
        var core = key.Trim().TrimEnd("0123456789!?.,;:#*+-_$%&/()=".ToCharArray());
        if (Common.Contains(key) || (core.Length > 0 && Common.Contains(core))) return true;
        if (key.Distinct().Count() <= 3) return true;
        const string rows = "01234567890123456789 abcdefghijklmnopqrstuvwxyz qwertzuiopasdfghjklyxcvbnm qwertyuiopasdfghjklzxcvbnm azertyuiopqsdfghjklmwxcvbn";
        return rows.Contains(key, StringComparison.Ordinal) || rows.Contains(new string([.. key.Reverse()]), StringComparison.Ordinal);
    }

    private static HashSet<string> LoadCommon()
    {
        using var stream = typeof(PasswordRules).Assembly.GetManifestResourceStream("common-passwords.txt")
            ?? throw new InvalidOperationException("Liste verbreiteter Kennwörter fehlt im Programm.");
        using var reader = new StreamReader(stream);
        var words = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0 && line[0] != '#') words.Add(NameKey.Fold(line.Trim()));
        }
        return words;
    }
}
