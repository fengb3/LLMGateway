using LLMGateway.Configuration;
using LLMGateway.Data.Entities;
using LLMGateway.Data.Repositories;
using LLMGateway.Models.Admin;
using LLMGateway.Models.OpenAI;
using Microsoft.Extensions.Options;

namespace LLMGateway.Endpoints;

public static class AdminProviderEndpoints
{
    public static WebApplication MapAdminProviderEndpoints(this WebApplication app)
    {
        var settings = app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;
        var group = app.MapGroup("/admin/providers");

        group.MapGet("/", async (IProviderRepository repo, CancellationToken ct) =>
        {
            var entities = await repo.GetAllAsync(ct);
            var responses = entities.Select(e => MapToResponse(e, settings)).ToList();
            return Results.Ok(responses);
        });

        group.MapGet("/{id:int}", async (int id, IProviderRepository repo, CancellationToken ct) =>
        {
            var entity = await repo.GetByIdAsync(id, ct);
            return entity is null
                ? Results.NotFound(new ErrorResponse
                {
                    Error = new ErrorDetail
                    {
                        Message = $"Provider with id '{id}' not found.",
                        Type = "invalid_request_error",
                        Code = "provider_not_found"
                    }
                })
                : Results.Ok(MapToResponse(entity, settings));
        });

        group.MapPost("/", async (HttpContext context, IProviderRepository repo, CancellationToken ct) =>
        {
            var request = await context.Request.ReadFromJsonAsync(
                AppJsonSerializerContext.Default.CreateProviderRequest, ct);

            if (request is null || string.IsNullOrWhiteSpace(request.Name)
                || !settings.Allows(request.BaseUrl)
                || !settings.ValidProviderKey(request.ApiKey))
            {
                return Results.BadRequest(new ErrorResponse
                {
                    Error = new ErrorDetail
                    {
                        Message = "Invalid provider settings or disallowed destination.",
                        Type = "invalid_request_error",
                        Code = "missing_fields"
                    }
                });
            }

            var existing = await repo.GetByNameAsync(request.Name, ct);
            if (existing is not null)
            {
                return Results.Conflict(new ErrorResponse
                {
                    Error = new ErrorDetail
                    {
                        Message = "Provider already exists.",
                        Type = "invalid_request_error",
                        Code = "duplicate_name"
                    }
                });
            }

            var entity = new ProviderEntity
            {
                Name = request.Name,
                BaseUrl = request.BaseUrl,
                ApiKey = request.ApiKey,
                Models = request.Models,
                IsEnabled = request.IsEnabled,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            var created = await repo.AddAsync(entity, ct);
            return Results.Created($"/admin/providers/{created.Id}", MapToResponse(created, settings));
        });

        group.MapPut("/{id:int}", async (int id, HttpContext context, IProviderRepository repo, CancellationToken ct) =>
        {
            var entity = await repo.GetByIdAsync(id, ct);
            if (entity is null)
            {
                return Results.NotFound(new ErrorResponse
                {
                    Error = new ErrorDetail
                    {
                        Message = $"Provider with id '{id}' not found.",
                        Type = "invalid_request_error",
                        Code = "provider_not_found"
                    }
                });
            }

            var request = await context.Request.ReadFromJsonAsync(
                AppJsonSerializerContext.Default.UpdateProviderRequest, ct);

            if (request is null || !settings.Allows(entity.BaseUrl) ||
                (request.BaseUrl is not null && request.BaseUrl != entity.BaseUrl) ||
                (request.ApiKey is not null && !settings.ValidProviderKey(request.ApiKey)))
                return Results.BadRequest();

            if (request.Name is not null)
                entity.Name = request.Name;
            if (request.ApiKey is not null)
                entity.ApiKey = request.ApiKey;
            if (request.Models is not null)
                entity.Models = request.Models;
            if (request.IsEnabled.HasValue)
                entity.IsEnabled = request.IsEnabled.Value;

            await repo.UpdateAsync(entity, ct);
            return Results.Ok(MapToResponse(entity, settings));
        });

        group.MapDelete("/{id:int}", async (int id, IProviderRepository repo, CancellationToken ct) =>
        {
            var entity = await repo.GetByIdAsync(id, ct);
            if (entity is null)
            {
                return Results.NotFound(new ErrorResponse
                {
                    Error = new ErrorDetail
                    {
                        Message = $"Provider with id '{id}' not found.",
                        Type = "invalid_request_error",
                        Code = "provider_not_found"
                    }
                });
            }

            await repo.DeleteAsync(id, ct);
            return Results.NoContent();
        });

        return app;
    }

    private static ProviderResponse MapToResponse(ProviderEntity entity, GatewayOptions settings)
    {
        return new ProviderResponse
        {
            Id = entity.Id,
            Name = entity.Name,
            BaseUrl = settings.Allows(entity.BaseUrl) ? entity.BaseUrl : string.Empty,
            ApiKey = "***",
            Models = entity.Models,
            IsEnabled = entity.IsEnabled,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt
        };
    }
}
