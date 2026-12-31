// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Art eines Einstellungsfelds; bestimmt Eingabefeld und Prüfung.</summary>
public enum SettingsFieldType
{
#pragma warning disable CS1591 // Namen sprechen für sich
    String, Text, Integer, Number, Boolean, Enum, List, Secret, Color, Language, TimeZone, Email, Url, Object,
#pragma warning restore CS1591
}

/// <summary>Auswahlmöglichkeit.</summary>
public sealed record SettingsOption(string Value, string LabelKey);

/// <summary>Beschreibung eines Felds für die Oberfläche.</summary>
public sealed record SettingsField
{
    /// <summary>Feldname (camelCase).</summary>
    public required string Name { get; init; }

    /// <summary>Art.</summary>
    public required SettingsFieldType Type { get; init; }

    /// <summary>Textschlüssel der Bezeichnung.</summary>
    public required string LabelKey { get; init; }

    /// <summary>Textschlüssel der Erläuterung.</summary>
    public required string DescriptionKey { get; init; }

    /// <summary>Pflichtfeld.</summary>
    public bool Required { get; init; }

    /// <summary>Kleinster Wert.</summary>
    public double? Min { get; init; }

    /// <summary>Größter Wert.</summary>
    public double? Max { get; init; }

    /// <summary>Größte Länge.</summary>
    public int? MaxLength { get; init; }

    /// <summary>Auswahl.</summary>
    public IReadOnlyList<SettingsOption>? Options { get; init; }

    /// <summary>Textschlüssel der Einheit.</summary>
    public string? UnitKey { get; init; }

    /// <summary>Recht, das dieses Feld zusätzlich zu dem des Bereichs braucht; ohne es bleibt der gespeicherte Wert.</summary>
    public string? Permission { get; init; }
}

/// <summary>Bereich der Einstellungen. Anlegen über <see cref="SettingsSection{T}"/>.</summary>
public abstract class SettingsSection
{
    private protected SettingsSection(string key, string permission)
    {
        Key = key;
        Permission = permission;
    }

    /// <summary>Schlüssel <c>modul.bereich</c>.</summary>
    public string Key { get; }

    /// <summary>Recht zum Ansehen und Ändern.</summary>
    public string Permission { get; }

    /// <summary>Modul.</summary>
    public string Module => Key.Split('.')[0];

    /// <summary>Textschlüssel der Überschrift.</summary>
    public string LabelKey => $"settings.{Key}";

    /// <summary>Textschlüssel der Erläuterung.</summary>
    public string DescriptionKey => $"settings.{Key}.description";

    /// <summary>Felder in der Reihenfolge der Darstellung.</summary>
    public abstract IReadOnlyList<SettingsField> Fields { get; }

    internal abstract Type ValueType { get; }

    internal abstract object Defaults { get; }

    internal abstract void Check(object value, Validation validation);

    internal abstract void CheckChange(object before, object after, IReadOnlySet<string> given, Validation validation);
}

/// <summary>
/// Beschreibt einen Bereich: Typ mit Vorgaben, Recht und Felder mit Grenzen. Jede öffentliche Eigenschaft von <typeparamref name="T"/> braucht
/// ein Feld (<see cref="Object{TValue}"/> für eigene Editoren). Texte: <c>settings.&lt;Schlüssel&gt;.&lt;Feld&gt;</c> und <c>….description</c>.
/// </summary>
/// <example><code>
/// services.AddSettings(new SettingsSection&lt;MailSettings&gt;("operations.mail", Permissions.OperationsMail)
///     .Text(s =&gt; s.Host, required: false).Integer(s =&gt; s.Port, 1, 65535).Secret(s =&gt; s.Password)
///     .Validate((s, v) =&gt; { if (s.Host is not null &amp;&amp; s.From is null) v.Add("from", "common.required"); }));
/// </code></example>
public sealed class SettingsSection<T>(string key, string permission) : SettingsSection(key, permission) where T : class, new()
{
    private readonly List<SettingsField> _fields = [];
    private readonly List<Action<T, Validation>> _checks = [];
    private readonly List<Action<T, T, IReadOnlySet<string>, Validation>> _changeChecks = [];

    /// <inheritdoc/>
    public override IReadOnlyList<SettingsField> Fields => _fields;

    internal override Type ValueType => typeof(T);

    internal override object Defaults { get; } = new T();

    /// <summary>Text; einzeilig oder mehrzeilig. <paramref name="check"/> liefert zu einem ungültigen Wert den Textschlüssel des Fehlers.</summary>
    public SettingsSection<T> Text(Expression<Func<T, string?>> field, bool required = true, int max = 200, bool multiline = false, Func<string, string?>? check = null) =>
        Add(field, new SettingsFieldSpec(multiline ? SettingsFieldType.Text : SettingsFieldType.String) { Required = required, MaxLength = max }, (name, value, v) =>
        {
            if (required) v.Required(name, value, max);
            else v.Text(name, value, max, multiline);
            if (!string.IsNullOrWhiteSpace(value) && check?.Invoke(value) is { } error) v.Add(name, error);
        });

    /// <summary>Ganzzahl in Grenzen. <paramref name="unit"/>: <c>minutes</c>, <c>hours</c>, <c>days</c>, <c>megabytes</c> …</summary>
    public SettingsSection<T> Integer(Expression<Func<T, int>> field, int min, int max, string? unit = null) =>
        Add(field, new SettingsFieldSpec(SettingsFieldType.Integer) { Required = true, Min = min, Max = max, Unit = unit }, (name, value, v) => v.Range(name, value, min, max));

    /// <summary>Kommazahl in Grenzen.</summary>
    public SettingsSection<T> Number(Expression<Func<T, double>> field, double min, double max, string? unit = null) =>
        Add(field, new SettingsFieldSpec(SettingsFieldType.Number) { Required = true, Min = min, Max = max, Unit = unit }, (name, value, v) =>
        {
            if (!double.IsFinite(value) || value < min || value > max) v.Add(name, "common.outOfRange", ("min", min), ("max", max));
        });

    /// <summary>Schalter.</summary>
    public SettingsSection<T> Flag(Expression<Func<T, bool>> field) => Add(field, new SettingsFieldSpec(SettingsFieldType.Boolean) { Required = true }, null);

    /// <summary>Auswahl aus einer Aufzählung. Texte: <c>settings.&lt;Schlüssel&gt;.&lt;Feld&gt;.&lt;Wert&gt;</c>.</summary>
    public SettingsSection<T> Choice<TEnum>(Expression<Func<T, TEnum>> field) where TEnum : struct, Enum
    {
        var name = NameOf(field);
        var options = Enum.GetValues<TEnum>().Select(e => new SettingsOption(EnumText.Of(e), $"settings.{Key}.{name}.{EnumText.Of(e)}")).ToList();
        return Add(field, new SettingsFieldSpec(SettingsFieldType.Enum) { Required = true, Options = options }, null);
    }

    /// <summary>Liste von Texten; <paramref name="check"/> liefert zu einem ungültigen Eintrag den Textschlüssel des Fehlers.</summary>
    public SettingsSection<T> List(Expression<Func<T, IReadOnlyList<string>>> field, int maxItems = 100, Func<string, string?>? check = null) =>
        Add(field, new SettingsFieldSpec(SettingsFieldType.List) { Max = maxItems }, (name, value, v) =>
        {
            if (value.Count > maxItems) v.Add(name, "common.tooMany", ("max", maxItems));
            foreach (var item in value)
            {
                if ((string.IsNullOrWhiteSpace(item) ? "common.required" : check?.Invoke(item)) is { } error) v.Add(name, error, ("value", item));
            }
        });

    /// <summary>Geheimnis: verschlüsselt gespeichert, nie zurückgegeben.</summary>
    public SettingsSection<T> Secret(Expression<Func<T, string?>> field, int max = 1000) =>
        Add(field, new SettingsFieldSpec(SettingsFieldType.Secret) { MaxLength = max }, (name, value, v) =>
        {
            if (value?.Length > max) v.Add(name, "common.tooLong", ("max", max));
        });

    /// <summary>Farbe <c>#rrggbb</c> oder leer.</summary>
    public SettingsSection<T> Color(Expression<Func<T, string?>> field) => Add(field, new SettingsFieldSpec(SettingsFieldType.Color), (name, value, v) =>
    {
        if (!string.IsNullOrEmpty(value) && !OperationsModule.ColorPattern().IsMatch(value)) v.Add(name, "common.colorInvalid");
    });

    /// <summary>Unterstützte Sprache.</summary>
    public SettingsSection<T> Language(Expression<Func<T, string?>> field) => Add(field, new SettingsFieldSpec(SettingsFieldType.Language) { Required = true }, (name, value, v) =>
    {
        if (value is null || !ProductInfo.Languages.Contains(value)) v.Add(name, "common.languageUnknown");
    });

    /// <summary>Zeitzone (IANA).</summary>
    public SettingsSection<T> TimeZone(Expression<Func<T, string?>> field) => Add(field, new SettingsFieldSpec(SettingsFieldType.TimeZone) { Required = true }, (name, value, v) =>
    {
        if (!TimeZones.IsKnown(value)) v.Add(name, "common.timeZoneUnknown");
    });

    /// <summary>E-Mail-Adresse.</summary>
    public SettingsSection<T> Email(Expression<Func<T, string?>> field, bool required = false) => Add(field, new SettingsFieldSpec(SettingsFieldType.Email) { Required = required, MaxLength = 254 }, (name, value, v) =>
    {
        if (required && string.IsNullOrWhiteSpace(value)) v.Add(name, "common.required");
        else v.Email(name, value);
    });

    /// <summary>Adresse mit <c>http</c> oder <c>https</c>, ohne Zugangsdaten.</summary>
    public SettingsSection<T> Url(Expression<Func<T, string?>> field, bool required = false) => Add(field, new SettingsFieldSpec(SettingsFieldType.Url) { Required = required, MaxLength = 500 }, (name, value, v) =>
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required) v.Add(name, "common.required");
        }
        else if (value.Length > 500 || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0) v.Add(name, "common.urlInvalid");
    });

    /// <summary>Zusammengesetzter Wert mit eigenem Editor in der Oberfläche; Prüfung über <see cref="Validate"/>.</summary>
    public SettingsSection<T> Object<TValue>(Expression<Func<T, TValue>> field) => Add(field, new SettingsFieldSpec(SettingsFieldType.Object), null);

    /// <summary>Prüfung über mehrere Felder. Feldnamen ohne Vorsatz angeben (<c>"from"</c>).</summary>
    public SettingsSection<T> Validate(Action<T, Validation> check)
    {
        _checks.Add(check);
        return this;
    }

    /// <summary>
    /// Prüfung einer Änderung gegen den gespeicherten Stand (vorher, nachher, mitgeschickte Felder). Nötig, wo ein gespeichertes Geheimnis an
    /// ein Ziel gebunden ist: Es wird nie ausgegeben, wer das Ziel ändert, darf es auch nicht dorthin umlenken.
    /// </summary>
    public SettingsSection<T> ValidateChange(Action<T, T, IReadOnlySet<string>, Validation> check)
    {
        _changeChecks.Add(check);
        return this;
    }

    /// <summary>
    /// Verlangt für das Ändern eines Felds ein weiteres Recht: für Angaben, die mehr bewirken als der übrige Bereich, etwa ein Ordner, in den der Server
    /// schreibt. Es wird vor allen anderen Prüfungen verlangt.
    /// </summary>
    public SettingsSection<T> Restrict<TValue>(Expression<Func<T, TValue>> field, string permission)
    {
        var index = _fields.FindIndex(f => f.Name == NameOf(field));
        _fields[index] = _fields[index] with { Permission = permission };
        return this;
    }

    internal override void Check(object value, Validation validation)
    {
        foreach (var check in _checks) check((T)value, validation);
    }

    internal override void CheckChange(object before, object after, IReadOnlySet<string> given, Validation validation)
    {
        foreach (var check in _changeChecks) check((T)before, (T)after, given, validation);
    }

    private SettingsSection<T> Add<TValue>(Expression<Func<T, TValue>> field, SettingsFieldSpec spec, Action<string, TValue, Validation>? check)
    {
        var name = NameOf(field);
        _fields.Add(new SettingsField
        {
            Name = name,
            Type = spec.Type,
            LabelKey = $"settings.{Key}.{name}",
            DescriptionKey = $"settings.{Key}.{name}.description",
            Required = spec.Required,
            Min = spec.Min,
            Max = spec.Max,
            MaxLength = spec.MaxLength,
            Options = spec.Options,
            UnitKey = spec.Unit is null ? null : $"common.unit.{spec.Unit}",
        });
        if (check is not null)
        {
            var get = field.Compile();
            _checks.Add((value, validation) => check(name, get(value), validation));
        }
        return this;
    }

    private static string NameOf<TValue>(Expression<Func<T, TValue>> field) =>
        field.Body is MemberExpression { Member: PropertyInfo property } ? JsonNamingPolicy.CamelCase.ConvertName(property.Name) : throw new ArgumentException("Erwartet wird eine Eigenschaft, z. B. s => s.Port.", nameof(field));

    private sealed record SettingsFieldSpec(SettingsFieldType Type)
    {
        public bool Required { get; init; }
        public double? Min { get; init; }
        public double? Max { get; init; }
        public int? MaxLength { get; init; }
        public string? Unit { get; init; }
        public IReadOnlyList<SettingsOption>? Options { get; init; }
    }
}

/// <summary>Zeitzonen mit IANA-Kennung.</summary>
public static class TimeZones
{
    private static readonly Lazy<IReadOnlyList<string>> Known = new(() =>
    [
        .. TimeZoneInfo.GetSystemTimeZones()
            .Select(z => z.HasIanaId ? z.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var iana) ? iana : null)
            .OfType<string>().Append("UTC").Append("Europe/Berlin")
            .Append(Local) // kann ein Zweitname sein, den die Liste des Systems auslässt, etwa Etc/UTC unter Ubuntu
            .Distinct().Order(StringComparer.Ordinal),
    ]);

    /// <summary>Auswahl für die Oberfläche.</summary>
    public static IReadOnlyList<string> All => Known.Value;

    /// <summary>Zeitzone dieses Rechners.</summary>
    public static string Local
    {
        get
        {
            var local = TimeZoneInfo.Local;
            return local.HasIanaId ? local.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var iana) ? iana : "UTC";
        }
    }

    /// <summary>Kennung ist auf diesem Rechner bekannt.</summary>
    public static bool IsKnown(string? id) => !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out _);
}

/// <summary>Bereich in der Liste.</summary>
public sealed record SettingsSummary(string Key, string Module, string Permission, string LabelKey, string DescriptionKey, IReadOnlyList<string> Fields, int Version, DateTimeOffset? UpdatedAt, PrincipalRef? UpdatedBy);

/// <summary>Bereich mit Werten, Vorgaben und Feldern.</summary>
public sealed record SettingsState(
    string Key, int Version, string LabelKey, string DescriptionKey, JsonObject Value, JsonObject Defaults, IReadOnlyList<SettingsField> Fields, DateTimeOffset? UpdatedAt, PrincipalRef? UpdatedBy);

/// <summary>Umsetzung von <see cref="ISettings"/> samt Dienst für die Einstellungsseiten.</summary>
internal sealed class SettingsService : ISettings, IDisposable
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(20);
    private readonly Db _db;
    private readonly ISecretProtector _secrets;
    private readonly IAuditLog _audit;
    private readonly IEventHub _events;
    private readonly Clock _clock;
    private readonly Dictionary<string, SettingsSection> _sections;
    private readonly ConcurrentDictionary<string, (long At, object Value)> _cache = new(StringComparer.Ordinal);
    private readonly IDisposable _listening;
    private int _generation;

    public SettingsService(Db db, ISecretProtector secrets, IAuditLog audit, IEventHub events, Clock clock, IEnumerable<SettingsSection> sections)
    {
        _db = db;
        _secrets = secrets;
        _audit = audit;
        _events = events;
        _clock = clock;
        _sections = sections.ToDictionary(s => s.Key, StringComparer.Ordinal);
        _listening = events.Listen("settings", _ => Forget());
    }

    public IReadOnlyCollection<SettingsSection> Sections => _sections.Values;

    public async Task<T> GetAsync<T>(string key) where T : class, new()
    {
        var section = Section(key);
        if (section.ValueType != typeof(T)) throw new InvalidOperationException($"Einstellungen „{key}“ sind vom Typ {section.ValueType.Name}, nicht {typeof(T).Name}.");
        return (T)await CachedAsync(section, default);
    }

    public async Task<T> GetAsync<T>(CancellationToken ct = default) where T : class, new() => (T)await CachedAsync(Section(typeof(T)), ct);

    public async Task<T> GetAsync<T>(DbSession session) where T : class, new() => (T)(await LoadAsync(session, Section(typeof(T)))).Value;

    public async Task UpdateAsync<T>(DbTx tx, Actor actor, Func<T, T> change) where T : class, new()
    {
        var section = Section(typeof(T));
        var (row, current) = await LoadAsync(tx, section);
        var next = change((T)current);
        var validation = new Validation();
        section.Check(next, validation);
        validation.ThrowIfInvalid();
        await StoreAsync(tx, actor, section, row, current, next, []);
    }

    /// <summary>Bereiche mit Geheimnissen, die der jetzige Hauptschlüssel nicht öffnet.</summary>
    public async Task<IReadOnlyList<string>> UnreadableSecretsAsync(CancellationToken ct = default)
    {
        var rows = await _db.ReadAsync(r => r.QueryAsync<Row>("SELECT key, value, version, updated_at, updated_by FROM settings ORDER BY key"), ct);
        return
        [
            .. rows.Where(r => _sections.TryGetValue(r.Key, out var section) && WindfangJson.ReadObject(r.Value) is var stored
                && section.Fields.Any(f => f.Type == SettingsFieldType.Secret && stored[f.Name] is { } cipher && !_secrets.IsCurrent(cipher.GetValue<string>())))
                .Select(r => r.Key),
        ];
    }

    public async Task<IReadOnlyList<SettingsSummary>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        var rows = (await _db.ReadAsync(r => r.QueryAsync<Row>("SELECT key, version, updated_at, updated_by FROM settings"), ct)).ToDictionary(r => r.Key);
        return
        [
            .. _sections.Values.Where(s => access.Has(s.Permission))
                .OrderBy(s => ModuleCatalog.Order.ToList().IndexOf(s.Module)).ThenBy(s => s.Key, StringComparer.Ordinal)
                .Select(s =>
                {
                    var row = rows.GetValueOrDefault(s.Key);
                    return new SettingsSummary(s.Key, s.Module, s.Permission, s.LabelKey, s.DescriptionKey, [.. s.Fields.Select(f => f.Name)], row?.Version ?? 0, row?.UpdatedAt, PrincipalRef.FromColumn(row?.UpdatedBy));
                }),
        ];
    }

    public async Task<SettingsState> ReadAsync(IAccess access, string key, CancellationToken ct = default)
    {
        var section = Allowed(access, key);
        return await _db.ReadAsync(async r =>
        {
            var (row, value) = await LoadAsync(r, section);
            return State(section, row, value);
        }, ct);
    }

    public async Task<SettingsState> WriteAsync(IAccess access, string key, JsonObject changes, int version, CancellationToken ct = default)
    {
        var section = Allowed(access, key);
        return await _db.WriteAsync(async tx =>
        {
            var (row, current) = await LoadAsync(tx, section);
            CheckVersion(row, version);
            RequireFields(access, section, current, changes);
            var next = Apply(section, current, changes);
            await StoreAsync(tx, access.Actor, section, row, current, next, changes);
            var (stored, value) = await LoadAsync(tx, section);
            return State(section, stored, value);
        }, ct);
    }

    public async Task<SettingsState> ResetAsync(IAccess access, string key, int version, CancellationToken ct = default)
    {
        var section = Allowed(access, key);
        return await _db.WriteAsync(async tx =>
        {
            var (row, current) = await LoadAsync(tx, section);
            CheckVersion(row, version);
            await StoreAsync(tx, access.Actor, section, row, current, DefaultsFor(access, section, current), null);
            var (stored, value) = await LoadAsync(tx, section);
            return State(section, stored, value);
        }, ct);
    }

    public void Dispose() => _listening.Dispose();

    private SettingsSection Section(string key) => _sections.GetValueOrDefault(key) ?? throw new InvalidOperationException($"Einstellungen „{key}“ sind nicht angemeldet.");

    private SettingsSection Section(Type type) =>
        _sections.Values.FirstOrDefault(s => s.ValueType == type) ?? throw new InvalidOperationException($"Einstellungen vom Typ {type.Name} sind nicht angemeldet.");

    private SettingsSection Allowed(IAccess access, string key)
    {
        var section = _sections.GetValueOrDefault(key) ?? throw CommonErrors.NotFound.Error();
        access.Require(section.Permission);
        return section;
    }

    private static void CheckVersion(Row? row, int version)
    {
        if ((row?.Version ?? 0) != version) throw CommonErrors.Changed.With(("version", row?.Version ?? 0));
    }

    private void Forget()
    {
        Interlocked.Increment(ref _generation);
        _cache.Clear();
    }

    /// <summary>Felder in Tagen, die sagen, wie lange der Server etwas aufhebt; Fristen für Konten und Freigaben gehören nicht dazu.</summary>
    public async Task<IReadOnlyList<(SettingsSection Section, string Field, int Days)>> RetentionAsync(CancellationToken ct = default)
    {
        var result = new List<(SettingsSection, string, int)>();
        foreach (var section in _sections.Values.Where(s => s.Module is not ("security" or "approval")).OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            if (section.Fields.All(f => f.UnitKey != "common.unit.days")) continue;
            var value = await CachedAsync(section, ct);
            foreach (var field in section.Fields.Where(f => f.UnitKey == "common.unit.days"))
                if (value.GetType().GetProperties().FirstOrDefault(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name) == field.Name)?.GetValue(value) is int days) result.Add((section, field.Name, days));
        }
        return result;
    }

    private async Task<object> CachedAsync(SettingsSection section, CancellationToken ct)
    {
        if (_cache.TryGetValue(section.Key, out var cached) && _clock.UnixMs - cached.At < CacheTime.TotalMilliseconds) return cached.Value;
        var generation = Volatile.Read(ref _generation);
        var (_, value) = await _db.ReadAsync(r => LoadAsync(r, section), ct);
        if (generation == Volatile.Read(ref _generation)) _cache[section.Key] = (_clock.UnixMs, value); // sonst inzwischen geändert
        return value;
    }

    private async Task<(Row? Row, object Value)> LoadAsync(DbSession session, SettingsSection section)
    {
        var row = await session.FirstAsync<Row>("SELECT key, value, version, updated_at, updated_by FROM settings WHERE key = @key", new { key = section.Key });
        if (row is null) return (null, section.Defaults);
        var stored = WindfangJson.ReadObject(row.Value);
        // Vorgaben zuerst: Felder, die es beim Speichern noch nicht gab, bekommen so ihre heutige Vorgabe.
        var merged = JsonSerializer.SerializeToNode(section.Defaults, section.ValueType, WindfangJson.Column)!.AsObject();
        foreach (var field in section.Fields)
        {
            if (!stored.TryGetPropertyValue(field.Name, out var value)) continue;
            merged[field.Name] = field.Type == SettingsFieldType.Secret && value is not null
                ? _secrets.IsCurrent(value.GetValue<string>()) ? _secrets.Unprotect(Purpose(section), value.GetValue<string>()) : null
                : value?.DeepClone();
        }
        return (row, merged.Deserialize(section.ValueType, WindfangJson.Column)!);
    }

    /// <summary>Felder mit einem eigenen Recht darf nur ändern, wer es hat; unverändert mitgeschickte stören nicht.</summary>
    private static void RequireFields(IAccess access, SettingsSection section, object current, JsonObject changes)
    {
        if (section.Fields.All(f => f.Permission is null || access.Has(f.Permission))) return;
        var before = JsonSerializer.SerializeToNode(current, section.ValueType, WindfangJson.Column)!.AsObject();
        foreach (var field in section.Fields)
            if (field.Permission is not null && changes.TryGetPropertyValue(field.Name, out var value) && !JsonNode.DeepEquals(before[field.Name], value)) access.Require(field.Permission);
    }

    /// <summary>Vorgaben; Felder, die der Handelnde nicht ändern darf, behalten ihren Wert.</summary>
    private static object DefaultsFor(IAccess access, SettingsSection section, object current)
    {
        var kept = section.Fields.Where(f => f.Permission is not null && !access.Has(f.Permission)).ToList();
        if (kept.Count == 0) return section.Defaults;
        var before = JsonSerializer.SerializeToNode(current, section.ValueType, WindfangJson.Column)!.AsObject();
        var next = JsonSerializer.SerializeToNode(section.Defaults, section.ValueType, WindfangJson.Column)!.AsObject();
        foreach (var field in kept) next[field.Name] = before[field.Name]?.DeepClone();
        return next.Deserialize(section.ValueType, WindfangJson.Column)!;
    }

    private static object Apply(SettingsSection section, object current, JsonObject changes)
    {
        var validation = new Validation();
        var merged = JsonSerializer.SerializeToNode(current, section.ValueType, WindfangJson.Column)!.AsObject();
        var given = changes.Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var (name, value) in changes)
        {
            var field = section.Fields.FirstOrDefault(f => f.Name == name);
            if (field is null) validation.Add($"value.{name}", "common.unknownField", ("name", name));
            else if (field.Type != SettingsFieldType.Secret) merged[name] = value?.DeepClone();
            else if (value is JsonValue secret && secret.TryGetValue<string>(out var text)) merged[name] = text.Length == 0 ? null : text;
            else if (value is not null and not JsonObject) validation.Add($"value.{name}", "common.wrongType");
            else given.Remove(name); // null und { "set": true } lassen das Geheimnis, wie es ist
        }
        validation.ThrowIfInvalid();
        object? next;
        try
        {
            next = merged.Deserialize(section.ValueType, WindfangJson.Api);
        }
        catch (JsonException ex)
        {
            validation.Add("value" + (ex.Path is { Length: > 1 } path ? path[1..] : ""), "common.wrongType");
            validation.ThrowIfInvalid();
            throw;
        }
        foreach (var field in section.Fields.Where(f => f.Type is not SettingsFieldType.Secret and not SettingsFieldType.Object))
        {
            // null in einem Feld, das keins sein darf (Listen, Pflichttexte), würde sonst erst beim Benutzen auffallen
            if (merged[field.Name] is null && (field.Required || field.Type == SettingsFieldType.List)) validation.Add($"value.{field.Name}", "common.required");
        }
        validation.ThrowIfInvalid();
        var inner = new Validation();
        section.Check(next!, inner);
        section.CheckChange(current, next!, given, inner);
        foreach (var (field, errors) in inner.Fields)
        {
            foreach (var error in errors) validation.Add($"value.{field}", error.Key, [.. (error.Args ?? new Dictionary<string, object?>()).Select(a => (a.Key, a.Value))]);
        }
        validation.ThrowIfInvalid();
        return next!;
    }

    private async Task StoreAsync(DbTx tx, Actor actor, SettingsSection section, Row? row, object current, object next, JsonObject? touched)
    {
        var before = JsonSerializer.SerializeToNode(current, section.ValueType, WindfangJson.Column)!.AsObject();
        var after = JsonSerializer.SerializeToNode(next, section.ValueType, WindfangJson.Column)!.AsObject();
        var changes = new AuditChanges();
        foreach (var field in section.Fields)
        {
            if (field.Type == SettingsFieldType.Secret) changes.Secret(field.Name, !JsonNode.DeepEquals(before[field.Name], after[field.Name]));
            else changes.Add(field.Name, before[field.Name], after[field.Name]);
        }
        if (!changes.Any && (row is null || touched is not null)) return;
        foreach (var field in section.Fields.Where(f => f.Type == SettingsFieldType.Secret))
        {
            if (after[field.Name] is { } plain) after[field.Name] = _secrets.Protect(Purpose(section), plain.GetValue<string>());
            else if (touched?.ContainsKey(field.Name) == false && row is not null) after[field.Name] = WindfangJson.ReadObject(row.Value)[field.Name]?.DeepClone(); // unlesbar, aber nicht angefasst
        }
        var version = (row?.Version ?? 0) + 1;
        var args = new { key = section.Key, value = after.ToJsonString(WindfangJson.Column), now = _clock.UnixMs, by = actor.ToRef().ToColumn(), version, old = version - 1 };
        if (row is null)
        {
            var added = await tx.ExecuteAsync("INSERT INTO settings (key, value, updated_at, updated_by, version) VALUES (@key, @value, @now, @by, @version) ON CONFLICT (key) DO NOTHING", args);
            if (added == 0) throw CommonErrors.Changed.Error();
        }
        else await tx.ExecuteOneAsync("UPDATE settings SET value = @value, updated_at = @now, updated_by = @by, version = @version WHERE key = @key AND version = @old", args);
        await _audit.AppendAsync(tx, actor, new AuditEntry(section.Module, "settings.updated") { Target = new AuditTarget("settings", section.Key, section.Key), Changes = changes.Items });
        tx.AfterCommit(Forget);
        _events.PublishAfter(tx, "settings", new { key = section.Key, version });
    }

    private static SettingsState State(SettingsSection section, Row? row, object value) => new(
        section.Key, row?.Version ?? 0, section.LabelKey, section.DescriptionKey, View(section, value), View(section, section.Defaults), section.Fields,
        row?.UpdatedAt, PrincipalRef.FromColumn(row?.UpdatedBy));

    private static JsonObject View(SettingsSection section, object value)
    {
        var json = JsonSerializer.SerializeToNode(value, section.ValueType, WindfangJson.Column)!.AsObject();
        foreach (var field in section.Fields.Where(f => f.Type == SettingsFieldType.Secret)) json[field.Name] = new JsonObject { ["set"] = json[field.Name] is not null };
        return json;
    }

    private static string Purpose(SettingsSection section) => $"settings.{section.Key}";

    private sealed class Row
    {
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
        public int Version { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
