// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Reflection;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace OpenDataHubVectorTileApi.OpenApi;

/// <summary>
/// Documents a required binary request body that the action reads from <c>Request.Body</c> itself, and the
/// query parameters the action requires. The action checks both itself rather than through <c>[Consumes]</c> and
/// <c>[BindRequired]</c>, so that every rejection is its own problem detail.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class StreamedRequestBodyAttribute(string mediaType, params string[] requiredQuery) : Attribute
{
    public string MediaType { get; } = mediaType;
    public string[] RequiredQuery { get; } = requiredQuery;
}

public sealed class StreamedRequestBodyFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.MethodInfo.GetCustomAttribute<StreamedRequestBodyAttribute>() is not { } body)
            return;
        foreach (var parameter in operation.Parameters ?? [])
            if (parameter is OpenApiParameter { In: ParameterLocation.Query } query && body.RequiredQuery.Contains(query.Name))
                query.Required = true;
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                [body.MediaType] = new() { Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" } }
            }
        };
    }
}
