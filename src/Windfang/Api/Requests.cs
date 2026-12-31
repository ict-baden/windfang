// SPDX-License-Identifier: MIT
using System.Globalization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Primitives;
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Api;

/// <summary>
/// Anfrage an eine Liste (<c>q</c>, <c>filter.*</c>, <c>sort</c>, <c>limit</c>, <c>cursor</c>) als Parameter eines Endpunkts:
/// <c>api.MapGet("/groups", (IAccess access, GroupService service, ListRequest list, CancellationToken ct) =&gt; service.ListAsync(access, list.Query, ct))</c>.
/// Unbekannte Angaben ergeben 400.
/// </summary>
public sealed class ListRequest
{
    private const string FilterPrefix = "filter.";

    private ListRequest(ListQuery query) => Query = query;

    /// <summary>Die Anfrage für <see cref="ListDefinition"/>.</summary>
    public ListQuery Query { get; }

    /// <summary>Wird von ASP.NET aufgerufen.</summary>
    public static ValueTask<ListRequest?> BindAsync(HttpContext context) => ValueTask.FromResult<ListRequest?>(Read(context));

    /// <summary>Liest die Anfrage; <paramref name="extra"/> nennt weitere erlaubte Angaben des Endpunkts.</summary>
    public static ListRequest Read(HttpContext context, params string[] extra)
    {
        var query = new ListQuery();
        var filters = new List<ListFilter>();
        foreach (var (name, values) in context.Request.Query)
        {
            if (name.StartsWith(FilterPrefix, StringComparison.Ordinal))
            {
                filters.AddRange(values.Where(v => !string.IsNullOrEmpty(v)).Select(v => new ListFilter(name[FilterPrefix.Length..], v!)));
                continue;
            }
            if (extra.Contains(name)) continue;
            var text = Single(name, values);
            query = name switch
            {
                "q" => query with { Text = text },
                "sort" => query with { Sort = text },
                "cursor" => query with { Cursor = text },
                "limit" => query with { Limit = Limit(text) },
                _ => throw BadParameter(name),
            };
        }
        return new ListRequest(query with { Filters = filters });
    }

    /// <summary>400 mit dem Namen der falschen Angabe.</summary>
    internal static ApiException BadParameter(string name) => CommonErrors.BadRequest.With(("name", name));

    private static string? Single(string name, StringValues values) => values.Count switch
    {
        0 => null,
        1 => string.IsNullOrEmpty(values[0]) ? null : values[0],
        _ => throw BadParameter(name),
    };

    private static int Limit(string? text)
    {
        if (text is null) return ListQuery.DefaultLimit;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= ListQuery.MaxLimit ? limit : throw BadParameter("limit");
    }
}

/// <summary>Fassung in Anfragen und Antworten.</summary>
public static class Versions
{
    /// <summary>
    /// Fassung, auf der eine Änderung beruht: Feld <c>version</c> im Rumpf, Kopf <c>If-Match</c> oder Angabe <c>?version=</c>. Fehlt sie, 428;
    /// widersprechen sie sich, 400.
    /// </summary>
    public static int Required(HttpContext context, int? body = null) => Optional(context, body) ?? throw CommonErrors.VersionRequired.Error();

    /// <summary>Wie <see cref="Required"/>, aber sie darf fehlen.</summary>
    public static int? Optional(HttpContext context, int? body = null)
    {
        var version = body;
        if (context.Request.Headers.IfMatch is [{ Length: > 0 } header, ..]) version = Combine(version, Parse(header.StartsWith("W/", StringComparison.Ordinal) ? header[2..].Trim('"') : header.Trim('"'), "If-Match"));
        if (context.Request.Query["version"] is [{ Length: > 0 } text, ..]) version = Combine(version, Parse(text, "version"));
        return version;
    }

    /// <summary>200 mit <c>ETag</c>.</summary>
    public static Ok<T> Ok<T>(HttpContext context, T value, int version)
    {
        SetETag(context, version);
        return TypedResults.Ok(value);
    }

    /// <summary>201 mit <c>ETag</c> und <c>Location</c>.</summary>
    public static Created<T> Created<T>(HttpContext context, string location, T value, int version)
    {
        SetETag(context, version);
        return TypedResults.Created("/api/v1" + location, value);
    }

    private static void SetETag(HttpContext context, int version) => context.Response.Headers.ETag = $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    private static int Parse(string text, string name) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : throw ListRequest.BadParameter(name);

    private static int Combine(int? one, int two) => one is null || one == two ? two : throw ListRequest.BadParameter("version");
}

/// <summary>Sammelaktion: Aktion und Kennungen.</summary>
public sealed record BulkRequest
{
    /// <summary>Größte Zahl von Einträgen je Aufruf.</summary>
    public const int MaxIds = 500;

    /// <summary>Aktion, z. B. <c>delete</c>.</summary>
    public string? Action { get; init; }

    /// <summary>Kennungen.</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    /// <summary>Prüft Pflichtangaben und Umfang.</summary>
    public (string Action, IReadOnlyList<string> Ids) Checked()
    {
        var validation = new Validation();
        if (string.IsNullOrEmpty(Action)) validation.Add("action", "common.required");
        if (Ids is null or { Count: 0 }) validation.Add("ids", "common.required");
        else if (Ids.Count > MaxIds) validation.Add("ids", "common.tooMany", ("max", MaxIds));
        validation.ThrowIfInvalid();
        return (Action!, Ids!);
    }
}

/// <summary>Kennungen, z. B. neue Mitglieder.</summary>
public sealed record IdList
{
    /// <summary>Kennungen.</summary>
    public IReadOnlyList<string>? Ids { get; init; }

    /// <summary>Prüft Pflichtangaben und Umfang.</summary>
    public IReadOnlyList<string> Checked() => new BulkRequest { Action = "ids", Ids = Ids }.Checked().Ids;
}

/// <summary>Liste ohne Blättern.</summary>
public sealed record ItemList<T>(IReadOnlyList<T> Items);
