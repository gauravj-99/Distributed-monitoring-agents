using System.ComponentModel.DataAnnotations;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Monitoring.Platform.Api.Models;
using Monitoring.Platform.Api.Services;

namespace Monitoring.Platform.Api.Endpoints;

/// <summary>Minimal API endpoints for agent registration.</summary>
public static class AgentRegistrationEndpoints
{
    /// <summary>Maps the agent registration endpoint.</summary>
    public static WebApplication MapAgentRegistration(this WebApplication app)
    {
        app.MapPost("/api/agents/register", RegisterAsync)
            .WithName("RegisterAgent")
            .WithSummary("Register or update an agent")
            .WithDescription(
                "Consumes a one-time enrollment token or authenticates an existing agent over HTTPS, " +
                "then returns its server identity and collection configuration.")
            .Produces<RegisterAgentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        app.MapPost("/api/v1/agents/register", RegisterAsync)
            .WithName("RegisterAgentV1")
            .WithSummary("Register or update an agent")
            .WithDescription(
                "Consumes a one-time enrollment token or authenticates an existing agent over HTTPS, " +
                "then returns its server identity and collection configuration.")
            .Produces<RegisterAgentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        return app;
    }

    private static async Task<Results<Ok<RegisterAgentResponse>, ValidationProblem, ProblemHttpResult>> RegisterAsync(
        HttpContext context,
        RegisterAgentRequest request,
        IAgentRegistry registry,
        CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.IsHttps)
        {
            return TypedResults.Problem(
                title: "HTTPS is required",
                detail: "Agent registration is accepted only over HTTPS.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var validationResults = new List<ValidationResult>();
        if (!Validator.TryValidateObject(
                request, new ValidationContext(request), validationResults, validateAllProperties: true))
        {
            var errors = validationResults
                .SelectMany(result => result.MemberNames.Select(member => (member, result.ErrorMessage)))
                .GroupBy(error => error.member)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(error => error.ErrorMessage ?? "Invalid value.").ToArray());
            return TypedResults.ValidationProblem(errors);
        }

        if (context.Request.Headers.Authorization.Count != 1)
        {
            return TypedResults.Problem(
                title: "Unauthorized",
                detail: "A valid bearer credential is required.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        string? authorization = context.Request.Headers.Authorization[0];
        if (authorization is null ||
            !AuthenticationHeaderValue.TryParse(authorization, out var credentials) ||
            !string.Equals(credentials.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(credentials.Parameter))
        {
            return TypedResults.Problem(
                title: "Unauthorized",
                detail: "A valid bearer credential is required.",
                statusCode: StatusCodes.Status401Unauthorized);
        }

        RegisterAgentResponse? response = await registry.RegisterAsync(
            request, credentials.Parameter, cancellationToken);
        return response is null
            ? TypedResults.Problem(
                title: "Unauthorized",
                detail: "The enrollment token or agent credential is invalid or expired.",
                statusCode: StatusCodes.Status401Unauthorized)
            : TypedResults.Ok(response);
    }
}
