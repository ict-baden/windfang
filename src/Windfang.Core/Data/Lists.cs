// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;

namespace Windfang.Core.Data;

/// <summary>
/// Anfrage an eine Liste, für alle Listen gleich: Suchtext, Bedingungen je Feld, Sortierung, Seitengröße, Zeiger. Welche Felder erlaubt
/// sind, legt die <see cref="ListDefinition"/> fest.
/// </summary>
public sealed record ListQuery
{
    /// <summary>Freier Suchtext.</summary>
    public string? Text { get; init; }

    /// <summary>Bedingungen in der Schreibweise der API; alle müssen zutreffen.</summary>
    public IReadOnlyList<ListFilter> Filters { get; init; } = [];

    /// <summary>Sortierfeld, mit <c>-</c> davor absteigend.</summary>
    public string? Sort { get; init; }

    /// <summary>Einträge je Seite, 1 bis <see cref="MaxLimit"/>.</summary>
    public int Limit { get; init; } = DefaultLimit;

    /// <summary>Zeiger aus der vorigen Antwort.</summary>
    public string? Cursor { get; init; }

    /// <summary>Vorgabe für <see cref="Limit"/>.</summary>
    public const int DefaultLimit = 100;

    /// <summary>Obergrenze für <see cref="Limit"/>.</summary>
    public const int MaxLimit = 500;

    /// <summary>Fügt eine Bedingung hinzu (für Aufrufe aus dem Programm).</summary>
    public ListQuery With(string field, string condition) => this with { Filters = [.. Filters, new ListFilter(field, condition)] };
}

/// <summary>
/// Eine Bedingung: <c>wert</c>, <c>a,b</c>, <c>!wert</c>, <c>~teil</c>, <c>!~teil</c>, <c>&gt;=</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&lt;</c>,
/// <c>null</c>, <c>!null</c>; ein <c>=</c> davor nimmt den Rest wörtlich.
/// </summary>
public sealed record ListFilter(string Field, string Condition);

/// <summary>Art eines Listenfelds.</summary>
public enum ListFieldKind
{
    /// <summary>Text; Vergleich ohne Groß-/Kleinschreibung.</summary>
    Text,

    /// <summary>Kennung oder Aufzählung; genauer Vergleich.</summary>
    Token,

    /// <summary>Ganzzahl.</summary>
    Number,

    /// <summary>Zeit (Unix-Millisekunden in der Spalte, ISO 8601 in der Anfrage).</summary>
    Time,

    /// <summary>Wahrheitswert.</summary>
    Flag,

    /// <summary>Zahl mit bis zu zwei Nachkommastellen, z. B. ein Maß in mm.</summary>
    Decimal,
}

/// <summary>
/// Beschreibt eine Liste: Abfrage und Erlaubnisliste der Felder zum Filtern und Sortieren. Geblättert wird über den Sortierwert und die
/// Kennung, nie über OFFSET. Einmal je Liste als <c>static readonly</c> anlegen.
/// </summary>
/// <example><code>
/// static readonly ListDefinition Computers = new ListDefinition("c.id, c.name, c.kind", "computers c", id: "c.id")
///     .Text("name", "c.name", sortKey: "c.name_key").Token("kind", "c.kind").Time("createdAt", "c.created_at")
///     .Search("c.name", "c.description").DefaultSort("name");
/// var page = await db.ReadAsync(r => Shipments.PageAsync&lt;ShipmentRow&gt;(r, query, "s.route_id {IN routes}", new { routes }));
/// </code></example>
public sealed class ListDefinition(string select, string from, string id)
{
    /// <summary>So viele Wörter darf ein Suchtext haben.</summary>
    public const int MaxWords = 20;

    private readonly Dictionary<string, Field> _fields = new(StringComparer.Ordinal);
    private readonly List<string> _search = [];
    private readonly List<string> _searchRelated = [];
    private string? _defaultSort;
    private int _countLimit = int.MaxValue;
    private bool _numericId;

    /// <summary>Textfeld. <paramref name="sortKey"/> ist der Ausdruck zum Sortieren (Spalte <c>name_key</c>).</summary>
    public ListDefinition Text(string name, string expression, string? sortKey = null, bool sortable = true) =>
        Add(new Field(name, ListFieldKind.Text, expression, sortable ? $"COALESCE({sortKey ?? expression}, '')" : null));

    /// <summary>Kennung oder Aufzählung.</summary>
    public ListDefinition Token(string name, string expression, bool sortable = true) =>
        Add(new Field(name, ListFieldKind.Token, expression, sortable ? $"COALESCE({expression}, '')" : null));

    /// <summary>Ganzzahl.</summary>
    public ListDefinition Number(string name, string expression, bool sortable = true, bool nullable = false) =>
        Add(new Field(name, ListFieldKind.Number, expression, sortable ? Sortable(expression, nullable) : null));

    /// <summary>Zeitspalte.</summary>
    public ListDefinition Time(string name, string expression, bool sortable = true, bool nullable = false) =>
        Add(new Field(name, ListFieldKind.Time, expression, sortable ? Sortable(expression, nullable) : null));

    /// <summary>Zahl mit bis zu zwei Nachkommastellen; nur zum Filtern. Die Spalte muss auf zwei Stellen gerundet sein, sonst trifft „gleich“ nicht.</summary>
    public ListDefinition Decimal(string name, string expression) => Add(new Field(name, ListFieldKind.Decimal, expression, null));

    /// <summary>Wahrheitswert (Spalte 0/1).</summary>
    public ListDefinition Flag(string name, string expression) => Add(new Field(name, ListFieldKind.Flag, expression, null));

    /// <summary>
    /// Zuordnung zu etwas anderem, z. B. Rolle eines Benutzers. <paramref name="condition"/> ist eine Bedingung, in der <c>{0}</c> für den
    /// Vergleich steht: <c>EXISTS (SELECT 1 FROM role_members m WHERE m.member_id = u.id AND m.role_id {0})</c>.
    /// </summary>
    public ListDefinition Related(string name, string condition) => Add(new Field(name, ListFieldKind.Token, condition, null) { IsRelated = true });

    /// <summary>
    /// Wie <see cref="Related"/>, aber mit Text: Auch „enthält“ geht, und Groß- und Kleinschreibung zählt nicht. Die verglichene Spalte muss
    /// deshalb selbst gefaltet sein: <c>EXISTS (SELECT 1 FROM catalog_texts i WHERE … AND {FOLD i.value} {0})</c>.
    /// </summary>
    public ListDefinition RelatedText(string name, string condition) => Add(new Field(name, ListFieldKind.Text, condition, null) { IsRelated = true });

    /// <summary>Spalten, die der freie Suchtext durchsucht. Jedes Wort muss in mindestens einer vorkommen.</summary>
    public ListDefinition Search(params string[] expressions)
    {
        _search.AddRange(expressions);
        return this;
    }

    /// <summary>
    /// Weitere Zeilen, die der freie Suchtext durchsucht. In <paramref name="condition"/> steht <c>{0}</c> für den Vergleich:
    /// <c>EXISTS (SELECT 1 FROM history_values v WHERE v.job_id = j.id AND {FOLD v.data} {0})</c>.
    /// </summary>
    public ListDefinition SearchRelated(string condition)
    {
        _searchRelated.Add(condition);
        return this;
    }

    /// <summary>Vorgabe der Sortierung, z. B. <c>-createdAt</c>.</summary>
    public ListDefinition DefaultSort(string sort)
    {
        _defaultSort = sort;
        return this;
    }

    /// <summary>Zählt höchstens bis zu dieser Zahl; darüber bleibt <see cref="Page{T}.Total"/> leer (große Verlaufstabellen).</summary>
    public ListDefinition CountUpTo(int limit)
    {
        _countLimit = limit;
        return this;
    }

    /// <summary>Die Kennung ist eine Zahl (laufende Nummer) statt Text.</summary>
    public ListDefinition NumericId()
    {
        _numericId = true;
        return this;
    }

    /// <summary>Holt eine Seite.</summary>
    /// <param name="session">Lese- oder Schreibsitzung.</param>
    /// <param name="query">Anfrage.</param>
    /// <param name="where">Feste Bedingung, z. B. wegen der Rechte. Nur eigener Text, nie Eingaben.</param>
    /// <param name="args">Parameter zu <paramref name="where"/>; Namen nicht mit <c>list_</c> beginnen.</param>
    public async Task<Page<T>> PageAsync<T>(DbSession session, ListQuery query, string? where = null, object? args = null)
    {
        var (condition, parameters) = Condition(query, where, args);
        var (field, descending) = SortOf(query);
        var limit = Math.Clamp(query.Limit, 1, ListQuery.MaxLimit);
        var direction = descending ? "DESC" : "ASC";
        var page = condition;
        if (query.Cursor is not null)
        {
            var cursor = Cursor.Read(query.Cursor, field.Name, descending, field.Kind is ListFieldKind.Text or ListFieldKind.Token, _numericId);
            page = And(page, $"({field.Sort}, {id}) {(descending ? "<" : ">")} (@list_value, @list_id)");
            parameters.Add("list_value", cursor.Value);
            parameters.Add("list_id", cursor.Id);
        }
        parameters.Add("list_limit", limit + 1);
        var rows = await session.QueryPairsAsync<T, CursorRow>(
            $"SELECT {select}, 1 AS list_split, {field.Sort} AS sort_value, {id} AS sort_id FROM {from}{Where(page)} ORDER BY {field.Sort} {direction}, {id} {direction} LIMIT @list_limit",
            parameters, "list_split");
        long? total = null;
        if (query.Cursor is null)
        {
            if (rows.Count <= limit) total = rows.Count;
            else if (_countLimit == int.MaxValue) total = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM {from}{Where(condition)}", parameters);
            else
            {
                parameters.Add("list_max", _countLimit + 1);
                var counted = await session.ScalarAsync<long>($"SELECT COUNT(*) FROM (SELECT 1 AS one FROM {from}{Where(condition)} LIMIT @list_max) counted", parameters);
                total = counted > _countLimit ? null : counted;
            }
        }
        var next = rows.Count > limit ? Cursor.Write(field.Name, descending, rows[limit - 1].Second) : null;
        return new Page<T>([.. rows.Take(limit).Select(r => r.First)], next, total);
    }

    /// <summary>Alle Treffer nacheinander, ohne Seiten – für Exporte. Zeiger und Seitengröße der Anfrage gelten nicht.</summary>
    public IAsyncEnumerable<T> StreamAsync<T>(DbSession session, ListQuery query, string? where = null, object? args = null, int max = int.MaxValue)
    {
        var (condition, parameters) = Condition(query, where, args);
        var (field, descending) = SortOf(query);
        var direction = descending ? "DESC" : "ASC";
        parameters.Add("list_limit", max);
        return session.StreamAsync<T>($"SELECT {select} FROM {from}{Where(condition)} ORDER BY {field.Sort} {direction}, {id} {direction} LIMIT @list_limit", parameters);
    }

    /// <summary>
    /// Bedingung und Parameter zu einer Anfrage, für eigene Auswertungen über dieselben Filter (Summen, Berichte). Leer, wenn nichts eingeschränkt ist.
    /// </summary>
    public (string Condition, DynamicParameters Parameters) Condition(ListQuery query, string? where = null, object? args = null)
    {
        var parameters = new DynamicParameters(args);
        var condition = where is null ? "" : $"({where})";
        var number = 0;
        foreach (var filter in query.Filters)
        {
            if (!_fields.TryGetValue(filter.Field, out var field) || filter.Condition.Contains('\0')) throw Bad("filter", filter.Field);
            condition = And(condition, Build(field, filter.Condition, parameters, ref number));
        }
        var words = (query.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0 && _search.Count == 0) throw Bad("filter", "q");
        // Nicht still kürzen: Das Ergebnis passte sonst nicht zur Eingabe.
        if (words.Length > MaxWords || query.Text?.Contains('\0') == true) throw Bad("search", "q");
        foreach (var word in words)
        {
            var name = $"list_{number++}";
            parameters.Add(name, Like.Contains(word));
            var test = $"LIKE @{name} ESCAPE '\\'";
            condition = And(condition, "(" + string.Join(" OR ", _search.Select(s => $"{{FOLD {s}}} {test}").Concat(_searchRelated.Select(s => s.Replace("{0}", test, StringComparison.Ordinal)))) + ")");
        }
        return (condition, parameters);
    }

    private ListDefinition Add(Field field)
    {
        _fields.Add(field.Name, field);
        return this;
    }

    private static string Sortable(string expression, bool nullable) => nullable ? $"COALESCE({expression}, -1)" : expression;

    private (Field Field, bool Descending) SortOf(ListQuery query)
    {
        var sort = string.IsNullOrEmpty(query.Sort) ? _defaultSort ?? throw new InvalidOperationException("Der Liste fehlt eine Vorgabe der Sortierung.") : query.Sort;
        var descending = sort.StartsWith('-');
        var name = descending ? sort[1..] : sort;
        return _fields.TryGetValue(name, out var field) && field.Sort is not null ? (field, descending) : throw Bad("sort", name);
    }

    private static string Build(Field field, string text, DynamicParameters parameters, ref int number)
    {
        if (text is "null" or "!null")
        {
            if (field.IsRelated) return (text == "null" ? "NOT " : "") + "(" + field.Expression.Replace("{0}", "IS NOT NULL", StringComparison.Ordinal) + ")";
            return $"{field.Expression} IS {(text == "null" ? "" : "NOT ")}NULL";
        }
        var negate = text.StartsWith('!');
        if (negate) text = text[1..];
        string condition;
        if (text.StartsWith('~'))
        {
            if (field.Kind != ListFieldKind.Text) throw Bad("filter", field.Name);
            var test = $"LIKE @{Parameter(parameters, Like.Contains(text[1..]), ref number)} ESCAPE '\\'";
            condition = field.IsRelated ? field.Expression.Replace("{0}", test, StringComparison.Ordinal) : $"{{FOLD COALESCE({field.Expression}, '')}} {test}";
        }
        else if (!text.StartsWith('=') && Comparison(text) is { } comparison)
        {
            if (field.Kind is ListFieldKind.Flag || field.IsRelated) throw Bad("filter", field.Name);
            condition = $"{Comparable(field)} {comparison} @{Parameter(parameters, Value(field, text[comparison.Length..]), ref number)}";
        }
        else
        {
            var values = text.StartsWith('=') ? [text[1..]] : Split(text);
            string test;
            if (field.Kind is ListFieldKind.Text or ListFieldKind.Token)
            {
                var name = Parameter(parameters, JsonList.Of(values.Select(v => (string)Value(field, v))), ref number);
                test = $"{{IN {name}}}";
            }
            else
            {
                var names = new List<string>();
                foreach (var value in values) names.Add("@" + Parameter(parameters, Value(field, value), ref number));
                test = $"IN ({string.Join(", ", names)})";
            }
            condition = field.IsRelated ? field.Expression.Replace("{0}", test, StringComparison.Ordinal) : $"{Comparable(field)} {test}";
        }
        return negate ? field.IsRelated ? $"NOT ({condition})" : $"({field.Expression} IS NULL OR NOT ({condition}))" : condition;
    }

    private static string Comparable(Field field) => field.Kind == ListFieldKind.Text ? $"{{FOLD {field.Expression}}}" : field.Expression;

    private static string? Comparison(string text) =>
        text.StartsWith(">=", StringComparison.Ordinal) ? ">=" : text.StartsWith("<=", StringComparison.Ordinal) ? "<=" : text.StartsWith('>') ? ">" : text.StartsWith('<') ? "<" : null;

    private static object Value(Field field, string text) => field.Kind switch
    {
        ListFieldKind.Text => NameKey.Fold(text),
        ListFieldKind.Token => text,
        ListFieldKind.Number when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) => number,
        ListFieldKind.Decimal when double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) => Math.Round(number, 2),
        ListFieldKind.Time when Times.TryParse(text, out var time) => time.ToUnixTimeMilliseconds(),
        ListFieldKind.Flag when text is "true" or "false" => text == "true" ? 1 : 0,
        _ => throw Bad("filter", field.Name),
    };

    private static List<string> Split(string text)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is ',' or '\\') current.Append(text[++i]);
            else if (text[i] == ',')
            {
                values.Add(current.ToString());
                current.Clear();
            }
            else current.Append(text[i]);
        }
        values.Add(current.ToString());
        return values.Count <= 500 ? values : throw Bad("filter", "");
    }

    private static string Parameter(DynamicParameters parameters, object value, ref int number)
    {
        var name = $"list_{number++}";
        parameters.Add(name, value);
        return name;
    }

    private static string And(string left, string right) => left.Length == 0 ? right : $"{left} AND {right}";

    private static string Where(string condition) => condition.Length == 0 ? "" : " WHERE " + condition;

    private static ApiException Bad(string part, string name) => CommonErrors.BadRequest.With(("part", part), ("name", name));

    private sealed record Field(string Name, ListFieldKind Kind, string Expression, string? Sort)
    {
        public bool IsRelated { get; init; }
    }

    internal sealed class CursorRow
    {
        public object? SortValue { get; set; }
        public object SortId { get; set; } = "";
    }

    /// <summary>Zeiger: Sortierfeld, Richtung, Sortierwert und Kennung des letzten Eintrags, mit kurzer Prüfsumme gegen Tippfehler.</summary>
    private static class Cursor
    {
        public static string Write(string field, bool descending, CursorRow row)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(new[] { field, descending ? "d" : "a", Text(row.SortValue), Text(row.SortId) });
            return Base64Url([.. SHA256.HashData(body).AsSpan(0, 4), .. body]);
        }

        public static (object? Value, object Id) Read(string text, string field, bool descending, bool isText, bool numericId)
        {
            try
            {
                var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(text);
                if (bytes.Length > 4 && SHA256.HashData(bytes.AsSpan(4)).AsSpan(0, 4).SequenceEqual(bytes.AsSpan(0, 4))
                    && JsonSerializer.Deserialize<string?[]>(bytes.AsSpan(4)) is [var name, var direction, var value, { } id]
                    && name == field && direction == (descending ? "d" : "a"))
                {
                    return (isText ? value ?? "" : long.Parse(value ?? "0", CultureInfo.InvariantCulture), numericId ? long.Parse(id, CultureInfo.InvariantCulture) : id);
                }
            }
            catch (Exception ex) when (ex is FormatException or JsonException or OverflowException)
            {
                // unten gemeldet
            }
            throw Bad("cursor", "cursor");
        }

        private static string? Text(object? value) => value switch
        {
            null => null,
            string text => text,
            _ => Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        };

        private static string Base64Url(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
    }
}
