// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Maschinenlesbare Beschreibung der API, aus den Endpunkten erzeugt.</summary>
internal static class OpenApi
{
    public const string Path = "/openapi.json";
    private const string DocumentName = "v1";
    private const string ErrorSchema = "Error";

    public static IServiceCollection AddWindfangOpenApi(this IServiceCollection services) => services.AddOpenApi(DocumentName, options =>
    {
        options.ShouldInclude = description => description.RelativePath?.StartsWith("api/", StringComparison.Ordinal) == true
            && description.ActionDescriptor.EndpointMetadata.OfType<EndpointCopy>().LastOrDefault() is { First: true }; // jeder Endpunkt steht einmal je Seite im Routing
        options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info = new OpenApiInfo { Title = $"{ProductInfo.Name} API", Version = ProductInfo.Version, Description =
                "Errors always have the form { \"error\": { \"code\", \"key\", \"args\", \"fields\"?, \"requestId\" } }. Titles, names and explanations come in the language of the parameter language (en, de, es, fr, zh-Hans), otherwise in that of Accept-Language. "
                + "Changing or deleting something that has a version needs that version: in the body, as If-Match or as the parameter version. "
                + "The server has three sides with addresses of their own: office, plant and management. Every operation names its sides; on any other side it does not exist (404). An API key and a session belong to one side." };
            document.Servers = [new OpenApiServer { Url = "/" }];
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
            {
                ["apiKey"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "bearer", Description = "Key of an API client." },
                ["session"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = SessionCookie.Name(Side.Office), Description = "Browser session; the name of the cookie is windfang_office, windfang_plant or windfang_management. Writing requests also need the header X-Windfang: 1." },
            };
            return Task.CompletedTask;
        });
        options.CreateSchemaReferenceId = info => info.Type.IsGenericType && info.Type.GetGenericTypeDefinition() == typeof(Optional<>) ? null : OpenApiOptions.CreateDefaultSchemaReferenceId(info);
        options.AddOperationTransformer(DescribeAsync);
        options.AddSchemaTransformer(FixSchemaAsync);
    });

    /// <summary>Ergänzt Anmeldung, nötiges Recht, Parameter von Listen und die Form der Fehler.</summary>
    private static async Task DescribeAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        if (metadata.OfType<EndpointAccess>().LastOrDefault() is { AllowAnonymous: false } access)
        {
            operation.Security =
            [
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("apiKey", context.Document)] = [] },
                new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference("session", context.Document)] = [] },
            ];
            var needed = access.AnyOf.Select(p => $"`{p}`").Concat(access.OnRoute.Select(r => $"`{EnumText.Of(r)}` on the route")).ToList();
            if (needed.Count > 0) operation.Description = $"Permission: {string.Join(" or ", needed)}. ";
        }
        if (metadata.OfType<EndpointSides>().LastOrDefault() is { } sides) operation.Description += $"Side: {string.Join(", ", sides.Sides.Select(EnumText.Of))}.";
        var parameters = context.Description.ParameterDescriptions;
        if (parameters.Any(p => p.Type == typeof(ListRequest)) || context.Description.RelativePath is "api/v1/audit/export")
        {
            operation.RequestBody = null;
            operation.Parameters = [.. (operation.Parameters ?? []).Where(p => p.In is ParameterLocation.Path || p.Name is "format")];
            foreach (var (name, type, description) in new[]
            {
                ("q", JsonSchemaType.String, "Search text."),
                ("sort", JsonSchemaType.String, "Field to sort by, with a leading - for descending."),
                ("limit", JsonSchemaType.Integer, "Items per page, 1 to 500, default 100."),
                ("cursor", JsonSchemaType.String, "Value of next from the previous page."),
            })
            {
                operation.Parameters.Add(new OpenApiParameter { Name = name, In = ParameterLocation.Query, Description = description, Schema = new OpenApiSchema { Type = type } });
            }
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = "filter", In = ParameterLocation.Query, Description = "Conditions as filter.<field>=<condition>.", Style = ParameterStyle.DeepObject, Explode = true,
                Schema = new OpenApiSchema { Type = JsonSchemaType.Object, AdditionalProperties = new OpenApiSchema { Type = JsonSchemaType.String } },
            });
        }
        var schema = await context.GetOrCreateSchemaAsync(typeof(ErrorBody), null, ct);
        context.Document?.AddComponent(ErrorSchema, schema);
        operation.Responses ??= [];
        operation.Responses["default"] = new OpenApiResponse
        {
            Description = "Error",
            Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = new OpenApiSchemaReference(ErrorSchema, context.Document) } },
        };
    }

    /// <summary>Typen mit eigener JSON-Form, die der Erzeuger nicht von selbst erkennt.</summary>
    private static async Task FixSchemaAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken ct)
    {
        var type = context.JsonTypeInfo.Type;
        if (Nullable.GetUnderlyingType(type) is { } inner && inner == typeof(DateTimeOffset))
        {
            schema.Type = JsonSchemaType.String | JsonSchemaType.Null;
            schema.Format = "date-time";
        }
        else if (type == typeof(DateTimeOffset))
        {
            schema.Type = JsonSchemaType.String;
            schema.Format = "date-time";
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Optional<>))
        {
            var value = await context.GetOrCreateSchemaAsync(type.GetGenericArguments()[0], null, ct);
            schema.Type = value.Type;
            schema.Format = value.Format;
            schema.Items = value.Items;
            schema.Properties = value.Properties;
            schema.AdditionalProperties = value.AdditionalProperties;
            schema.Enum = value.Enum;
            schema.Required = value.Required;
        }
    }
}
