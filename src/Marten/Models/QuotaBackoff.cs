using System.Net.Http.Headers;

namespace Marten.Models;

/// <summary>Per model call, not per agent: a successful call leaves no penalty on the next one.</summary>
internal sealed class QuotaBackoff {
	int targetSeconds = 5;

	internal static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now) =>
		header?.Delta ?? (header?.Date is { } date ? (date > now ? date - now : TimeSpan.Zero) : null);

	internal TimeSpan Next(TimeSpan? hint) {
		if(hint is { } delay && delay >= TimeSpan.Zero) return delay;
		// Jitter even the first retry, and keep spreading retries after the ceiling is reached.
		var ceiling = targetSeconds;
		targetSeconds = Math.Min(60, 2 * ceiling);
		return TimeSpan.FromSeconds(ceiling * (0.8 + 0.2 * Random.Shared.NextDouble()));
	}
}
