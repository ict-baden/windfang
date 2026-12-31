// SPDX-License-Identifier: MIT
using System.Globalization;
using Windfang.Core;

namespace Windfang.Hosting;

/// <summary>Sprache einer Anfrage nach <c>Accept-Language</c>, für die wenigen Texte, die der Server selbst schreibt.</summary>
internal static class RequestLanguage
{
    /// <summary>Erste angebotene Sprache der Oberfläche, sonst Englisch.</summary>
    public static string Of(HttpContext context) =>
        context.Request.Headers.AcceptLanguage.ToString().Split(',').Select(l => ProductInfo.MatchLanguage(l.Split(';')[0].Trim())).FirstOrDefault(l => l is not null) ?? "en";

}
