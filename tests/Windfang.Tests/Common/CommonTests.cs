// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Windfang.Core;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Common;

/// <summary>Kleine gemeinsame Bausteine.</summary>
public sealed partial class CommonTests
{
    /// <summary>
    /// Was nur auf SQLite ginge: PostgreSQL unterscheidet bei Parametern keine Groß- und Kleinschreibung (@id und @Id wären derselbe Wert),
    /// und Listen brauchen {IN …}.
    /// </summary>
    [Fact]
    public void Sql_parameters_work_on_both_databases()
    {
        var folder = Path.Combine(RepositoryFolder(), "src", "Windfang.Core");
        var separator = Path.DirectorySeparatorChar;
        var mixed = new List<string>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}")))
        {
            foreach (Match text in SqlText().Matches(File.ReadAllText(file)))
            {
                var names = SqlParameter().Matches(text.Value).Select(m => m.Groups[1].Value).Distinct().ToList();
                if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count || text.Value.Contains(" IN @", StringComparison.Ordinal)) mixed.Add($"{Path.GetFileName(file)}: {text.Value}");
            }
        }
        Assert.Empty(mixed);
    }

    [Fact]
    public void Error_codes_are_unique_in_range_and_documented()
    {
        var codes = ServerHost.Modules.ErrorCodes();
        Assert.True(codes.Count > 30);
        Assert.Equal(codes.Count, codes.Select(c => c.Code).Distinct().Count());
        Assert.Equal(codes.Count, codes.Select(c => c.Key).Distinct().Count());
        Assert.All(codes, c => Assert.Matches("^WFG-[1-8][0-9]{3}$", c.Code));
        var documented = File.ReadAllText(Path.Combine(RepositoryFolder(), "docs", "error-codes.md"));
        var rows = DocumentedCode().Matches(documented).ToDictionary(m => m.Groups[1].Value, m => (Status: m.Groups[2].Value, Key: m.Groups[3].Value));
        Assert.Empty(codes.Where(c => rows.GetValueOrDefault(c.Code) != (c.Status.ToString(), c.Key)).Select(c => $"{c.Code} {c.Status} {c.Key}"));
        Assert.Empty(rows.Keys.Except(codes.Select(c => c.Code)));
    }

    [Fact]
    public void Ids_are_sortable_by_time_and_recognised()
    {
        var early = Ids.New(DateTimeOffset.UnixEpoch.AddYears(50));
        var late = Ids.New(DateTimeOffset.UnixEpoch.AddYears(51));
        Assert.True(string.CompareOrdinal(early, late) < 0);
        Assert.True(Ids.IsValid(early));
        Assert.Equal(7, Guid.ParseExact(early, "N").Version);
        Assert.InRange(Guid.ParseExact(early, "N").Variant, 8, 11);
        var now = DateTimeOffset.UtcNow;
        var same = Enumerable.Range(0, 20_000).Select(_ => Ids.New(now)).ToList();
        Assert.Equal(same.Distinct().Order(StringComparer.Ordinal), same); // auch innerhalb einer Millisekunde in der Reihenfolge der Vergabe
        foreach (var bad in new[] { null, "", early[1..], early.ToUpperInvariant(), early[..31] + "g" }) Assert.False(Ids.IsValid(bad));
    }

    [Theory]
    [InlineData("  Lager  1 ", "lager 1")]
    [InlineData("Ｌａｇｅｒ", "lager")]
    [InlineData("STRAßE", "straße")]
    [InlineData("É", "é")]
    [InlineData(null, "")]
    public void Name_keys_ignore_case_width_and_spaces(string? name, string key) => Assert.Equal(key, NameKey.Of(name));

    [Fact]
    public void Optional_fields_know_whether_they_were_sent()
    {
        var input = JsonSerializer.Deserialize<GroupInput>("""{ "name": "A", "description": null }""", WindfangJson.Api)!;
        Assert.Equal((true, "A"), (input.Name.HasValue, input.Name.Value));
        Assert.Equal((true, null), (input.Description.HasValue, input.Description.Value));
        Assert.False(input.Email.HasValue);
    }

    [Theory]
    [InlineData("""{ "name": 5 }""", "name")]
    [InlineData("""{ "members": [{ "kind": "bad", "id": "x" }] }""", "members[0].kind")]
    [InlineData("""{ "members": [{ "gibtesnicht": 1 }] }""", "members[0].gibtesnicht")]
    [InlineData("""{ "permissions": [1] }""", "permissions[0]")]
    public void Read_errors_name_the_place(string json, string path)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RoleInput>(json, WindfangJson.Api));
        Assert.Equal(path, WindfangJson.PathOf(error));
    }

    [Fact]
    public void Times_are_utc_with_milliseconds()
    {
        Assert.True(Times.TryParse("2026-08-03T10:15:00+02:00", out var time));
        Assert.Equal("2026-08-03T08:15:00.000Z", Times.Format(time));
        Assert.False(Times.TryParse("3.8.2026", out _));
        Assert.Equal("\"2026-08-03T08:15:00.000Z\"", JsonSerializer.Serialize(time, WindfangJson.Api));
    }

    [Fact]
    public void Enumerations_are_text_only()
    {
        Assert.Equal("apiClient", EnumText.Of(PrincipalKind.ApiClient));
        Assert.True(EnumText.TryParse<PrincipalKind>("apiClient", out _));
        foreach (var bad in new[] { "1", "", "user,group", "gruppe" }) Assert.False(EnumText.TryParse<PrincipalKind>(bad, out _));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<PrincipalKind>("1", WindfangJson.Api));
    }

    [Theory]
    [InlineData("a@example.com", true)]
    [InlineData("vorname.name+x@mail.example.co.uk", true)]
    [InlineData("a@b", true)]
    [InlineData("a@@example.com", false)]
    [InlineData("a@example.com, b@example.com", false)]
    [InlineData("a@example.com\r\nBcc: x@example.com", false)]
    [InlineData("<a@example.com>", false)]
    [InlineData("@example.com", false)]
    public void Mail_addresses_carry_no_header_tricks(string text, bool ok) => Assert.Equal(ok, MailAddressText.IsValid(text));

    [Fact]
    public void Csv_quotes_and_defuses_formulas()
    {
        Assert.Equal("a;1;\"b;c\";\"d \"\"e\"\"\";\"zwei\nZeilen\";\r\n", Csv.Line(';', "a", 1, "b;c", "d \"e\"", "zwei\nZeilen", null));
        foreach (var bad in new[] { "=1+1", "+1", "-1", "@SUM(A1)", "\t=1" }) Assert.StartsWith("'", Csv.Line(',', bad).TrimStart('"'));
        Assert.Equal("-5\r\n", Csv.Line(',', -5));

        // Trennt das Programm woanders als die Datei, beginnt mitten im Text eine Zelle, und Anführungszeichen helfen dort nicht.
        foreach (var file in new[] { ',', ';' })
        {
            foreach (var other in new[] { ',', ';', '\t', '\n' })
            {
                foreach (var bad in new[] { "=1+1", "+1", "-1", "@SUM(A1)", "\"=1&\"" })
                {
                    var line = Csv.Line(file, "x", $"PC{other}{bad}{other}x");
                    Assert.DoesNotContain(line.Split(other), cell => cell.TrimStart('"') is ['=' or '+' or '-' or '@', ..]);
                }
            }
        }
        Assert.Equal("\"PC-01, Halle 3 - Linie 1; a=b\"\r\n", Csv.Line(',', "PC-01, Halle 3 - Linie 1; a=b")); // gewöhnlicher Text bleibt
        Assert.Equal((';', ','), (Csv.Separator("de"), Csv.Separator("en")));
    }

    [Fact]
    public void Messages_follow_the_same_rules_as_the_browser()
    {
        string Format(string text, string language, params (string, object?)[] args) => MessageFormat.Format(text, language, args.ToDictionary(a => a.Item1, a => a.Item2));

        Assert.Equal("Hallo Anna", Format("Hallo {name}", "de", ("name", "Anna")));
        const string plural = "{n, plural, =0 {nichts} one {# Rechner} other {# Rechner}}";
        Assert.Equal(["nichts", "1 Rechner", "1.234 Rechner"], new object[] { 0, 1, 1234 }.Select(n => Format(plural, "de", ("n", n))));
        Assert.Equal("0 one", Format("{n, plural, one {# one} other {# other}}", "fr", ("n", 0)));
        Assert.Equal("1 other", Format("{n, plural, one {# one} other {# other}}", "zh-Hans", ("n", 1)));
        Assert.Equal("gesperrt", Format("{s, select, active {aktiv} locked {gesperrt} other {?}}", "de", ("s", "locked")));
        Assert.Equal("innen 2 {x}", Format("{a, select, other {innen {n, plural, other {#}}}} '{x}'", "de", ("n", 2), ("a", "")));
        Assert.Equal("it's", Format("it''s", "en"));
        Assert.Equal("fehlt: ", Format("fehlt: {x}", "en"));
        Assert.Equal("kaputt {n, plural, one {x}", Format("kaputt {n, plural, one {x}", "en", ("n", 1)));
    }

    [Fact]
    public void Permissions_are_complete_and_free_of_circles()
    {
        Assert.Equal(Permissions.All.Count, Permissions.All.Select(p => p.Key).Distinct().Count());
        foreach (var permission in Permissions.All)
        {
            Assert.All(permission.Requires, r => Assert.NotNull(Permissions.Find(r)));
            var complete = Permissions.Complete([permission.Key]);
            Assert.Contains(permission.Key, complete);
            Assert.All(complete, c => Assert.All(Permissions.Find(c)!.Requires, r => Assert.Contains(r, complete)));
        }
        var constants = typeof(Permissions).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);
        Assert.Equal(constants.Order(), Permissions.All.Select(p => p.Key).Order());
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36 Edg/140.0.0.0", "Edge 140 · Windows")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:146.0) Gecko/20100101 Firefox/146.0", "Firefox 146 · Linux")]
    [InlineData("curl/8.1", "curl/8.1")]
    [InlineData("", null)]
    public void Browsers_get_a_short_name(string agent, string? name) => Assert.Equal(name, ClientNames.Describe(agent));

    [Fact]
    public void Problem_places_are_empty_when_unknown() => Assert.Equal("", WindfangJson.PathOf(Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<JsonObject>("", WindfangJson.Api))));

    internal static string RepositoryFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Windfang.slnx"))) folder = folder.Parent;
        return folder?.FullName ?? throw new InvalidOperationException("Der Quellordner ist nicht zu finden.");
    }

    [GeneratedRegex("""
        "{3}[\s\S]*?"{3}|"[^"\n]*@[^"\n]*"
        """)]
    private static partial Regex SqlText();

    [GeneratedRegex(@"@(\w+)")]
    private static partial Regex SqlParameter();

    [GeneratedRegex(@"^\| (WFG-\d{4}) \| (\d{3}) \| `([^`]+)` \|", RegexOptions.Multiline)]
    private static partial Regex DocumentedCode();
}
