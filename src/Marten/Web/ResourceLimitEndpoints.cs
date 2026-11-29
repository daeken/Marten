using System.Text.Json;
using System.Text.Json.Serialization;
using Marten.Agents;
using Marten.Storage;
using Microsoft.AspNetCore.Http.Features;

namespace Marten.Web;

internal static class ResourceLimitEndpoints {
	const int MaxLimit = 1024;
	const int MaxBodyBytes = 512;
	static readonly JsonSerializerOptions UpdateJson = new() { AllowDuplicateProperties = false };

	internal static void MapResourceLimits(this RouteGroupBuilder api, AgentManager manager) {
		var routes = api.MapGroup("/config").WithMetadata(OperatorRoute.LocalBearer);
		routes.MapGet("/resource-limits", () => Snapshot(manager.Config));
		routes.MapPost("/resource-limits", (Delegate)((HttpContext ctx) => Update(ctx, manager)));
	}

	static IResult Snapshot(Config config) => Results.Ok(new {
		maxRunningAgents = config.MaxRunningAgents,
		maxConcurrentModelCalls = config.MaxConcurrentModelCalls,
	});

	static IResult Invalid() => Results.Problem(
		$"Send a JSON object with both maxRunningAgents and maxConcurrentModelCalls as integers from 0 through {MaxLimit}.", statusCode: 400);

	static async Task<IResult> Update(HttpContext ctx, AgentManager manager) {
		if(!ctx.Request.HasJsonContentType() || ctx.Request.ContentLength > MaxBodyBytes) return Invalid();
		if(ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
			feature.MaxRequestBodySize = MaxBodyBytes;
		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
		timeout.CancelAfter(TimeSpan.FromSeconds(5));
		var buffer = new byte[MaxBodyBytes + 1];
		UpdateRequest? request;
		try {
			var size = await ctx.Request.Body.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
			if(size > MaxBodyBytes) return Invalid();
			request = JsonSerializer.Deserialize<UpdateRequest>(buffer.AsSpan(0, size), UpdateJson);
			timeout.Token.ThrowIfCancellationRequested();
		} catch(JsonException) { return Invalid(); }
		catch(BadHttpRequestException) { return Invalid(); }
		catch(OperationCanceledException) { return Results.StatusCode(408); }
		if(request?.MaxRunningAgents is not (>= 0 and <= MaxLimit) ||
			request.MaxConcurrentModelCalls is not (>= 0 and <= MaxLimit)) return Invalid();
		try {
			return Snapshot(manager.SetResourceLimits(request.MaxRunningAgents.Value, request.MaxConcurrentModelCalls.Value));
		} catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException) {
			return Results.Problem("The resource limits could not be saved.", statusCode: 500);
		}
	}

	[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
	sealed record UpdateRequest {
		[JsonPropertyName("maxRunningAgents")] public int? MaxRunningAgents { get; init; }
		[JsonPropertyName("maxConcurrentModelCalls")] public int? MaxConcurrentModelCalls { get; init; }
	}
}
