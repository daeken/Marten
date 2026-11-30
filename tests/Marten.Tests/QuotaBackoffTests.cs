using System.Net.Http.Headers;
using Marten.Models;
using Xunit;

namespace Marten.Tests;

public class QuotaBackoffTests {
	[Fact]
	public void OnlyUnhintedRetriesAdvanceTheJitteredFallback() {
		var policy = new QuotaBackoff();
		foreach(var ceiling in new[] { 5, 10, 20, 40, 60, 60, 60 }) {
			Assert.Equal(TimeSpan.FromMinutes(20), policy.Next(TimeSpan.FromMinutes(20)));
			Assert.Equal(TimeSpan.Zero, policy.Next(TimeSpan.Zero));
			Assert.InRange(policy.Next(null).TotalSeconds, ceiling * 0.8, ceiling);
		}
		Assert.InRange(new QuotaBackoff().Next(null).TotalSeconds, 4, 5);
	}

	[Fact]
	public void AcceptsDeltaOrDateAndTreatsAnElapsedDateAsDueNow() {
		var now = DateTimeOffset.UnixEpoch;
		var delay = TimeSpan.FromMinutes(3);
		Assert.Null(QuotaBackoff.RetryAfter(null, now));
		Assert.Equal(delay, QuotaBackoff.RetryAfter(new RetryConditionHeaderValue(delay), now));
		Assert.Equal(delay, QuotaBackoff.RetryAfter(new RetryConditionHeaderValue(now + delay), now));
		Assert.Equal(TimeSpan.Zero, QuotaBackoff.RetryAfter(new RetryConditionHeaderValue(now - delay), now));
	}
}
