// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Tests.Data;

/// <summary>Filtern, Sortieren und Blättern, auf beiden Datenbanken mit demselben Ergebnis.</summary>
public sealed class ListTests
{
    private static readonly ListDefinition Items = new ListDefinition("i.*", "items i", "i.id")
        .Text("name", "i.name", "i.name_key").Token("kind", "i.kind").Number("size", "i.size", nullable: true).Time("at", "i.at").Flag("active", "i.active")
        .Related("tag", "EXISTS (SELECT 1 FROM item_tags t WHERE t.item_id = i.id AND t.tag {0})").Search("i.name", "COALESCE(i.note, '')").DefaultSort("name");

    private static readonly (string Id, string Name, string Kind, int? Size, bool Active, string? Note, string[] Tags)[] Rows =
    [
        ("1", "Äpfel", "obst", 5, true, null, ["rot", "süß"]), ("2", "apfelmus", "glas", 12, true, "100% Frucht", ["süß"]), ("3", "Birne", "obst", null, false, null, []),
        ("4", "Zwetschge_1", "obst", 3, true, "blau, reif", ["blau"]), ("5", "ZWETSCHGE 2", "obst", 3, false, null, ["blau"]), ("6", "É clair", "glas", 40, true, null, []),
    ];

    [DbTheory]
    public async Task Filters_mean_the_same_on_both_databases(DatabaseKind kind)
    {
        await using var server = await PrepareAsync(kind);
        async Task<string> Ids(string field, string condition) => string.Concat((await PageAsync(server, new ListQuery { Sort = "size" }.With(field, condition))).Items.Select(i => i.Id).Order());

        Assert.Equal("1", await Ids("name", "äpfel"));
        Assert.Equal("2", await Ids("name", "~APFEL"));
        Assert.Equal("45", await Ids("name", "~zwetschge"));
        Assert.Equal("4", await Ids("name", "~e_"));
        Assert.Equal("1236", await Ids("name", "!~zwetschge"));
        Assert.Equal("26", await Ids("kind", "glas"));
        Assert.Equal("123456", await Ids("kind", "glas,obst"));
        Assert.Equal("1345", await Ids("kind", "!glas"));
        Assert.Equal("", await Ids("kind", "=glas,obst"));
        Assert.Equal("26", await Ids("size", ">=12"));
        Assert.Equal("45", await Ids("size", "<5"));
        Assert.Equal("145", await Ids("size", "3,5"));
        Assert.Equal("3", await Ids("size", "null"));
        Assert.Equal("12456", await Ids("size", "!null"));
        Assert.Equal("1236", await Ids("size", "!3"));
        Assert.Equal("35", await Ids("active", "false"));
        Assert.Equal("12", await Ids("tag", "süß"));
        Assert.Equal("1245", await Ids("tag", "süß,blau"));
        Assert.Equal("36", await Ids("tag", "null"));
        Assert.Equal("36", await Ids("tag", "!süß,blau"));
        Assert.Equal("3456", await Ids("at", $">={Times.Format(DateTimeOffset.FromUnixTimeMilliseconds(3000))}"));
    }

    [DbTheory]
    public async Task Search_takes_words_literally_in_any_order(DatabaseKind kind)
    {
        await using var server = await PrepareAsync(kind);
        async Task<string> Ids(string text) => string.Concat((await PageAsync(server, new ListQuery { Text = text })).Items.Select(i => i.Id).Order());

        Assert.Equal("2", await Ids("frucht apfel"));
        Assert.Equal("2", await Ids("100%"));
        Assert.Equal("4", await Ids("_1"));
        Assert.Equal("", await Ids("\\"));
        Assert.Equal("6", await Ids("é"));
        Assert.Equal("123456", await Ids("   "));
    }

    [DbTheory]
    public async Task Paging_returns_every_item_once_in_the_same_order(DatabaseKind kind)
    {
        await using var server = await PrepareAsync(kind);
        foreach (var sort in new[] { "name", "-name", "size", "-size", "kind", "-kind", "at", "-at" })
        {
            var all = (await PageAsync(server, new ListQuery { Sort = sort })).Items.Select(i => i.Id).ToList();
            Assert.Equal(6, all.Count);
            foreach (var limit in new[] { 1, 2, 4, 5 })
            {
                var found = new List<string>();
                string? cursor = null;
                do
                {
                    var page = await PageAsync(server, new ListQuery { Sort = sort, Limit = limit, Cursor = cursor });
                    Assert.Equal(cursor is null ? 6 : null, page.Total);
                    found.AddRange(page.Items.Select(i => i.Id));
                    cursor = page.Next;
                }
                while (cursor is not null);
                Assert.Equal(all, found);
            }
        }
        // SQLite ordnet den gefalteten Namen nach Codepunkten, PostgreSQL nach der Sortierung der Datenbank (tools/dev/postgres.ps1: ICU).
        string[] expected = kind == DatabaseKind.Sqlite ? ["2", "3", "5", "4", "1", "6"] : ["1", "2", "3", "6", "5", "4"];
        Assert.Equal(expected, (await PageAsync(server, new ListQuery { Sort = "name" })).Items.Select(i => i.Id));
    }

    [Fact]
    public async Task Bad_queries_name_the_reason()
    {
        await using var server = await PrepareAsync(DatabaseKind.Sqlite);
        var next = (await PageAsync(server, new ListQuery { Limit = 2 })).Next!;
        foreach (var query in new[]
        {
            new ListQuery().With("gibtesnicht", "1"), new ListQuery().With("size", "viel"), new ListQuery().With("size", "~1"), new ListQuery().With("active", "ja"), new ListQuery().With("at", "gestern"),
            new ListQuery().With("tag", ">=a"), new ListQuery { Sort = "tag" }, new ListQuery { Sort = "name; DROP TABLE items" }, new ListQuery { Cursor = "unsinn" },
            new ListQuery { Cursor = next, Sort = "-name" }, new ListQuery { Cursor = next, Sort = "size" }, new ListQuery { Cursor = next[..^2] + "xx" },
        })
        {
            Assert.Equal(CommonErrors.BadRequest.Code, (await Assert.ThrowsAsync<ApiException>(() => PageAsync(server, query))).Code);
        }
    }

    [DbTheory]
    public async Task Fixed_conditions_combine_with_filters_and_totals_stop_at_the_limit(DatabaseKind kind)
    {
        await using var server = await PrepareAsync(kind);
        var page = await server.Db.ReadAsync(r => Items.PageAsync<Item>(r, new ListQuery().With("active", "true"), "i.kind {IN kinds} OR i.id = @extra", new { kinds = JsonList.Of(["glas"]), extra = "3" }));
        Assert.Equal(["2", "6"], page.Items.Select(i => i.Id));

        var limited = new ListDefinition("i.*", "items i", "i.id").Text("name", "i.name").DefaultSort("name").CountUpTo(4);
        Assert.Null((await server.Db.ReadAsync(r => limited.PageAsync<Item>(r, new ListQuery { Limit = 2 }))).Total);
        Assert.Equal(4, (await server.Db.ReadAsync(r => limited.PageAsync<Item>(r, new ListQuery { Limit = 2 }, "i.kind = 'obst'"))).Total);

        var streamed = await server.Db.ReadAsync(async r =>
        {
            var ids = new List<string>();
            await foreach (var item in Items.StreamAsync<Item>(r, new ListQuery { Sort = "-size" }, max: 3)) ids.Add(item.Id);
            return ids;
        });
        Assert.Equal(["6", "2", "1"], streamed);
    }

    private static Task<Page<Item>> PageAsync(WindfangFixture server, ListQuery query) => server.Db.ReadAsync(r => Items.PageAsync<Item>(r, query));

    private static async Task<WindfangFixture> PrepareAsync(DatabaseKind kind)
    {
        var server = await WindfangFixture.StartAsync(kind);
        await server.Db.WriteAsync(async tx =>
        {
            // PostgreSQL vergleicht Schlüssel sonst nach der Sprache der Datenbank; das prüft die Reihenfolge unten mit.
            await tx.ExecuteAsync("CREATE TABLE items (id TEXT NOT NULL PRIMARY KEY, name TEXT NOT NULL, name_key TEXT NOT NULL, kind TEXT NOT NULL, size INTEGER NULL, at BIGINT NOT NULL, active INTEGER NOT NULL, note TEXT NULL)");
            await tx.ExecuteAsync("CREATE TABLE item_tags (item_id TEXT NOT NULL, tag TEXT NOT NULL)");
            foreach (var row in Rows)
            {
                await tx.ExecuteAsync("INSERT INTO items (id, name, name_key, kind, size, at, active, note) VALUES (@Id, @Name, @key, @Kind, @Size, @at, @Active, @Note)",
                    new { row.Id, row.Name, key = NameKey.Of(row.Name), row.Kind, row.Size, at = long.Parse(row.Id) * 1000, row.Active, row.Note });
                foreach (var tag in row.Tags) await tx.ExecuteAsync("INSERT INTO item_tags (item_id, tag) VALUES (@Id, @tag)", new { row.Id, tag });
            }
        });
        return server;
    }

    private sealed class Item
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}
