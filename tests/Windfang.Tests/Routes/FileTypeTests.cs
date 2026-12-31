// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Routes;
using Windfang.Tests.Fakes;
using Windfang.Tests.Inspection;

namespace Windfang.Tests.Routes;

/// <summary>Eigene Dateitypen und der Vorschlag aus Beispielen.</summary>
public sealed class FileTypeTests
{
    [DbTheory]
    public async Task A_file_type_lives_until_no_route_needs_it(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddFakeInspections());
        var admin = await server.SignInAsync();
        var type = (await admin.PostAsync("/file-types", new { name = "Steuerungsprojekt", extensions = new[] { " .AP17 ", "*.ap18", "ap17" }, magic = "50 4B 03 04", container = "zip", maxBytes = 1000 }).Ok()).Json;
        var (id, path) = ((string)type["id"]!, $"/file-types/{type["id"]}");
        Assert.StartsWith("custom.", id, StringComparison.Ordinal);
        Assert.Equal(["ap17", "ap18"], type["extensions"]!.AsArray().Select(e => (string)e!));
        Assert.Equal("504b0304", (string)type["magic"]!);

        var route = (await admin.PostAsync("/routes", new { name = "Projekte", policy = new { allowedTypes = new[] { id } } }).Ok()).Json;
        Assert.Equal("Projekte", (string)(await admin.GetAsync(path).Ok()).Json["routes"]![0]!["name"]!);
        await admin.DeleteAsync(path + "?version=1").Fails(RoutesErrors.FileTypeInUse);
        await admin.PatchAsync(path, new { minBytes = 2000, version = 1 }).Fails(CommonErrors.Invalid);
        await admin.PatchAsync(path, new { container = (string?)null, magic = "", version = 1 }).Ok();
        await admin.DeleteAsync($"/routes/{route["id"]}?version=1").Ok();
        await admin.DeleteAsync(path + "?version=2").Ok();
        Assert.Empty((await admin.GetAsync("/file-types").Ok()).Json["items"]!.AsArray());
        Assert.Contains((await admin.GetAsync("/file-types/known").Ok()).Json["items"]!.AsArray(), t => (string)t!["id"]! == "pdf");
    }

    [Theory]
    [InlineData("""{ "name": "a", "extensions": ["tar.gz"] }""", "extensions", "filetypes.extensionInvalid")]
    [InlineData("""{ "name": "a", "extensions": [] }""", "extensions", "common.required")]
    [InlineData("""{ "name": "a", "extensions": ["x"], "magic": "5" }""", "magic", "filetypes.magicInvalid")]
    [InlineData("""{ "name": "a", "extensions": ["x"], "magic": "zz" }""", "magic", "filetypes.magicInvalid")]
    [InlineData("""{ "name": "a", "extensions": ["x"], "container": "pe" }""", "container", "common.unknownValue")]
    [InlineData("""{ "extensions": ["x"] }""", "name", "common.required")]
    public async Task Wrong_input_names_its_field(string json, string field, string error)
    {
        await using var server = await WindfangFixture.StartAsync();
        Assert.Equal([error], (await (await server.SignInAsync()).PostAsync("/file-types", json)).Is(CommonErrors.Invalid).FieldErrors(field));
    }

    [Fact]
    public async Task A_sample_tells_what_the_type_looks_like()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        async Task<Answer> SuggestAsync(params (string Name, byte[] Content)[] samples) => await admin.PostAsync("/file-types/suggest", new { samples = samples.Select(s => new { name = s.Name, size = 3_000_000, head = s.Content.Take(65536).ToArray() }) });

        // Ein Behälter genügt als Erkennungszeichen, auch wenn nur der Anfang der Datei ankommt
        var zip = InspectionFlowTests.Zip(("projekt.xml", new byte[200]), ("daten.bin", System.Security.Cryptography.RandomNumberGenerator.GetBytes(100_000)));
        var packed = (await SuggestAsync(("Linie2.AP17", zip))).IsOk().Json;
        Assert.Equal(("zip", "", "ap17", 50L << 20), ((string?)packed["container"], (string)packed["magic"]!, (string)packed["extensions"]![0]!, (long)packed["maxBytes"]!));

        // Zwei Beispiele zeigen, wo die Kennung endet
        byte[] Project(byte version, byte length) => [.. "PRJ"u8, 0, 7, version, length, 0, 200, 201, 202];
        var two = (await SuggestAsync(("a.xyz", Project(1, 9)), ("b.xyz", Project(2, 9)))).IsOk().Json;
        Assert.Equal((null, "50524a0007"), ((string?)two["container"], (string)two["magic"]!));
        Assert.Empty(two["hints"]!.AsArray());
        var one = (await SuggestAsync(("a.xyz", Project(1, 9)))).IsOk().Json;
        Assert.Equal(("50524a00", "oneSample"), ((string)one["magic"]!, (string)one["hints"]![0]!));

        Assert.Equal(["noPattern"], (await SuggestAsync(("a.xyz", [1, 200, 0, 3]), ("b.xyz", [9, 201, 0, 3]))).IsOk().Json["hints"]!.AsArray().Select(h => (string)h!));
        Assert.Contains("known", (await SuggestAsync(("a.pdf", "%PDF-1.7\n%\n"u8.ToArray()))).IsOk().Text, StringComparison.Ordinal);
        Assert.Contains("program", (await SuggestAsync(("a.dll", [.. "MZ"u8, .. new byte[200]]))).IsOk().Text, StringComparison.Ordinal);

        Assert.NotEmpty((await SuggestAsync()).Is(CommonErrors.Invalid).FieldErrors("samples"));
        Assert.Equal(["filetypes.sampleEmpty"], (await SuggestAsync(("a.xyz", []))).Is(CommonErrors.Invalid).FieldErrors("samples"));
    }
}
