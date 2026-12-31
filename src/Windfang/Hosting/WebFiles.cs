// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Windfang.Core;

namespace Windfang.Hosting;

/// <summary>Dateien der Oberfläche: eingebettet in das Programm, beim Entwickeln direkt aus dem Quellordner.</summary>
internal sealed class WebFiles
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new() { Mappings = { [".mjs"] = "text/javascript", [".webmanifest"] = "application/manifest+json" } };

    public WebFiles()
        : this(FindProvider())
    {
    }

    public WebFiles(IFileProvider files) => Files = files;

    /// <summary>Dateien unter <c>wwwroot</c>.</summary>
    public IFileProvider Files { get; }

    /// <summary>Lizenzhinweise fremder Bestandteile.</summary>
    public static string ThirdPartyNotices()
    {
        using var reader = new StreamReader(typeof(WebFiles).Assembly.GetManifestResourceStream("THIRD-PARTY-NOTICES.txt")!);
        return reader.ReadToEnd();
    }

    /// <summary>Module mit Sprachdateien, aus den vorhandenen Dateien abgeleitet (<c>/i18n/index.json</c>).</summary>
    public IReadOnlyList<string> TextModules() =>
    [
        .. Files.GetDirectoryContents("i18n").Where(f => !f.IsDirectory && f.Name.EndsWith(".en.json", StringComparison.Ordinal))
            .Select(f => f.Name[..^".en.json".Length]).Order(StringComparer.Ordinal),
    ];

    public void Use(WebApplication app)
    {
        app.Use((context, next) =>
        {
            if (context.Request.Path.Value == "/") context.Request.Path = "/index.html";
            return next(context);
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = Files,
            ContentTypeProvider = ContentTypes,
            // Immer nachfragen (304 bei gleichem Stand): Nach einer Aktualisierung passen Oberfläche und Server sofort zusammen.
            OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
        });
    }

    private static IFileProvider FindProvider()
    {
        var assembly = typeof(WebFiles).Assembly;
        var source = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "SourceWwwroot")?.Value;
        return source is not null && Directory.Exists(source) ? new PhysicalFileProvider(Path.GetFullPath(source)) : new ManifestEmbeddedFileProvider(assembly, "wwwroot");
    }
}

/// <summary>Texte des Servers aus den Sprachdateien der Oberfläche.</summary>
internal sealed class Texts(WebFiles files, ILogger<Texts> log) : ITexts
{
    private const string Fallback = "en";
    private readonly Lazy<IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> _texts = new(() => Load(files, log));

    public string Get(string language, string key, IReadOnlyDictionary<string, object?>? args = null)
    {
        var use = ProductInfo.MatchLanguage(language) ?? Fallback;
        if (!_texts.Value[use].TryGetValue(key, out var text))
        {
            use = Fallback;
            if (!_texts.Value[use].TryGetValue(key, out text)) return key;
        }
        return MessageFormat.Format(text, use, args is null || args.Values.All(v => v is null or string or int or long) ? args : args.ToDictionary(a => a.Key, a => Value(use, a.Value)));
    }

    /// <summary>
    /// Wert für einen Platzhalter. Was aus einer JSON-Spalte kommt, wird zu Zahl oder Text; <c>{ key, args }</c> ist selbst ein Text und
    /// wird übersetzt, auch in einer Liste (wie <c>argText</c> in <c>ui/i18n.js</c>).
    /// </summary>
    private object? Value(string language, object? value) => value switch
    {
        LocalizedText text => Get(language, text.Key, text.Args),
        IEnumerable<LocalizedText> texts => string.Join(", ", texts.Select(t => Get(language, t.Key, t.Args))),
        JsonElement json => json.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => json.GetString(),
            JsonValueKind.Number => json.TryGetDecimal(out var number) ? number : json.GetDouble(),
            JsonValueKind.Array => string.Join(", ", json.EnumerateArray().Select(e => Value(language, e))),
            JsonValueKind.Object when json.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String => Get(language, key.GetString()!,
                json.TryGetProperty("args", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value) : null),
            _ => json.ToString(),
        },
        _ => value,
    };

    public bool Has(string key) => _texts.Value.Values.Any(t => t.ContainsKey(key));

    private static Dictionary<string, IReadOnlyDictionary<string, string>> Load(WebFiles files, ILogger log)
    {
        var all = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var language in ProductInfo.Languages)
        {
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var module in files.TextModules())
            {
                var file = files.Files.GetFileInfo($"i18n/{module}.{language}.json");
                if (!file.Exists) continue;
                try
                {
                    using var stream = file.CreateReadStream();
                    using var document = JsonDocument.Parse(stream);
                    foreach (var text in document.RootElement.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String)) texts[text.Name] = text.Value.GetString()!;
                }
                catch (JsonException ex)
                {
                    log.LogError("Sprachdatei {Module}.{Language}.json ist ungültig: {Message}", module, language, ex.Message);
                }
            }
            all[language] = texts;
        }
        return all;
    }
}
