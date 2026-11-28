// SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>
//
// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace OpenDataHubVectorTileApi.Services.Layers;

/// <summary>
/// Lets an ingest write through only with <c>Authorization: Bearer GEO_INGEST_TOKEN</c>, on an instance with ingest
/// enabled. As an authorization filter it answers 401 or 404 before the body or the parameters are looked at.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireIngestTokenAttribute() : TypeFilterAttribute(typeof(IngestTokenFilter));

public sealed class IngestTokenFilter(LayerOptions options, ProblemDetailsFactory problems) : IAuthorizationFilter
{
    private readonly byte[] _expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(options.IngestToken));

    public void OnAuthorization(AuthorizationFilterContext context)
    {
        // An instance without ingest does not serve the write routes at all, so a misrouted write is told so instead of
        // being told its token is wrong.
        if (!options.IngestEnabled)
        {
            Refuse(context, StatusCodes.Status404NotFound,
                "Ingest is not served by this instance (GEO_INGEST_ENABLED=false); route writes to an ingest instance.");
            return;
        }
        var header = context.HttpContext.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(header[7..])), _expectedHash))
            Refuse(context, StatusCodes.Status401Unauthorized, "A valid ingest bearer token is required.");
    }

    private void Refuse(AuthorizationFilterContext context, int status, string detail) =>
        context.Result = new ObjectResult(problems.CreateProblemDetails(context.HttpContext, status, detail: detail))
        {
            StatusCode = status,
            ContentTypes = { "application/problem+json" }
        };
}
