using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Applies HTTPS and management-key authorization to platform control-plane APIs.</summary>
internal static class ManagementApiAuthorization
{
    public static bool TryAuthorize(
        HttpRequest request,
        string configuredKey,
        out IResult? failure)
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
