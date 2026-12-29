using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Monitoring.Platform.Api.Services;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Applies HTTPS and management-key authorization to platform control-plane APIs.</summary>
internal static class ManagementApiAuthorization
{
    public static bool TryAuthorize(
        HttpRequest request,
        string configuredKey,
        string requiredScope,
        out IResult? failure,
        bool allowDashboardScope = true)
    {
        failure = null;
        if (!request.IsHttps)
        {
            failure = TypedResults.Problem(
                title: "HTTPS is required",
                detail: "Management API requests are accepted only over HTTPS.",
                statusCode: StatusCodes.Status400BadRequest);
            return false;
        }

        if (request.HttpContext.User.Identity?.IsAuthenticated == true && allowDashboardScope)
        {
            bool hasScope = request.HttpContext.User.Claims
                .Where(claim => claim.Type is "scp" or "scope")
                .SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Contains(requiredScope, StringComparer.Ordinal);
            if (!hasScope)
            {
                failure = TypedResults.Problem(
                    title: "Forbidden",
                    detail: "The access token does not grant the required dashboard scope.",
                    statusCode: StatusCodes.Status403Forbidden);
                return false;
            }

            request.HttpContext.Response.Headers.CacheControl = "no-store";
            return true;
        }

        if (string.IsNullOrWhiteSpace(configuredKey))
        {
            failure = TypedResults.Problem(
                title: "Management API is not configured",
                detail: "Set Platform:ManagementApiKey before using management endpoints.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
            return false;
        }

        if (request.Headers["X-Management-Key"].Count != 1)
        {
            failure = TypedResults.Problem(
                title: "Unauthorized",
                detail: "A valid management API key is required.",
                statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }

        string? suppliedKey = request.Headers["X-Management-Key"][0];
        byte[] expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
        byte[] suppliedHash = SHA256.HashData(Encoding.UTF8.GetBytes(suppliedKey ?? string.Empty));
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, suppliedHash))
            {
                failure = TypedResults.Problem(
                    title: "Unauthorized",
                    detail: "A valid management API key is required.",
                    statusCode: StatusCodes.Status401Unauthorized);
                return false;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(suppliedHash);
        }

        request.HttpContext.Response.Headers.CacheControl = "no-store";
        return true;
    }
}
