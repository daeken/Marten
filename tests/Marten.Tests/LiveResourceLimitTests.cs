using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Storage;
using Marten.Tools;
using Marten.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

namespace Marten.Tests;

public class LiveResourceLimitTests {
	static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);
	static Task<IDisposable> Take(SlotPool pool, CancellationToken ct = default) => pool.Take(() => { }, ct);

	[Fact]
	public async Task GrowthAccruesOnlyTheNewCapacityAndAdmitsInFifoOrder() {
		var pool = new SlotPool(1);
		using var active = await Take(pool);
		var first = Take(pool);
		var second = Take(pool);
		var third = Take(pool);
		pool.Resize(3);
		using var a = await first.WaitAsync(Deadline);
		using var b = await second.WaitAsync(Deadline);
		Assert.False(third.IsCompleted);
		var newcomer = Take(pool);
		a.Dispose();
		using var c = await third.WaitAsync(Deadline);
		a.Dispose(); // A duplicate dispose cannot grant another lease.
		Assert.False(newcomer.IsCompleted);
		b.Dispose();
		using var d = await newcomer.WaitAsync(Deadline);
	}

	[Fact]
	public async Task ShrinkCountsExistingLeasesIncludingThoseAcquiredWhenUnlimited() {
		var pool = new SlotPool(1);
		using var first = await Take(pool);
		var queued = Take(pool);
		pool.Resize(0);
		using var second = await queued.WaitAsync(Deadline);
		using var third = await Take(pool).WaitAsync(Deadline);
		pool.Resize(1);
		var blocked = Take(pool);
		first.Dispose();
		second.Dispose();
		Assert.False(blocked.IsCompleted);
		third.Dispose();
		using var next = await blocked.WaitAsync(Deadline);
	}

	[Fact]
	public async Task CancellationRemovesQueuedWaitersAndDoesNotStealCapacity() {
		var pool = new SlotPool(1);
		using var active = await Take(pool);
		using var cts = new CancellationTokenSource();
		var canceledHead = Take(pool, cts.Token);
		var survivor = Take(pool);
		var canceledTail = Take(pool, cts.Token);
		cts.Cancel();
		foreach(var pending in new[] { canceledHead, canceledTail, Take(pool, cts.Token) }) {
			var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Deadline));
			Assert.Equal(cts.Token, ex.CancellationToken);
		}
		Assert.False(survivor.IsCompleted);
		active.Dispose();
		using var admitted = await survivor.WaitAsync(Deadline);
		var next = Take(pool);
		Assert.False(next.IsCompleted);
		admitted.Dispose();
		using var final = await next.WaitAsync(Deadline);
	}

	[Fact]
	public async Task WaitCallbackFailureReturnsAConcurrentGrant() {
		var pool = new SlotPool(1);
		using var active = await Take(pool);
		await Assert.ThrowsAsync<InvalidOperationException>(() => pool.Take(() => {
			pool.Resize(2);
			throw new InvalidOperationException();
		}, default));
		using var next = await Take(pool).WaitAsync(Deadline);
	}

	[Fact]
	public async Task LocalBearerRoutesPersistAndResizeTogetherButRejectWritesDuringDrainOrSaveFailure() {
		using var dir = new TempDir();
		var home = new Home(dir.File("home"));
		var initial = new Config { MaxRunningAgents = 1, MaxConcurrentModelCalls = 1, Model = "unchanged", Slots = new() { ["build"] = 1 } };
		initial.Save(home);
		var manager = new AgentManager(home, initial, new FakeBackend(), new ToolRegistry());
		var pairing = new DevicePairing(home);
		var pairedToken = pairing.Redeem(pairing.Create()!.Code, "fixture")!;
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders();
		builder.WebHost.UseUrls("http://127.0.0.1:0");
		await using var app = builder.Build();
		Security? security = null;
		app.UseRouting();
		app.Use(next => ctx => security!.Middleware(next)(ctx));
		app.Use(next => ReleaseDrainEndpoints.GateWrites(manager.Restart, next));
		app.MapGroup("/api").MapResourceLimits(manager);
		await app.StartAsync();
		var uri = new Uri(app.Urls.Single());
		security = new Security(home, new Config { Port = uri.Port, PairingOrigin = "https://paired.example" }) {
			Pairing = pairing, ClientAuth = t => t == "outside" ? t : null,
		};
		using var client = new HttpClient { BaseAddress = uri, Timeout = Deadline };
		const string Path = "/api/config/resource-limits";
		const string update = """{"maxRunningAgents":2,"maxConcurrentModelCalls":3}""";
		const string shrink = """{"maxRunningAgents":1,"maxConcurrentModelCalls":1}""";
		async Task Check(HttpStatusCode status, string? body = null, string? bearer = null, string? query = null,
			string? host = null, bool forwarded = false, int agents = 0, int models = 0) {
			using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, Path + query);
			if(body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
			if(bearer != null) request.Headers.Authorization = new("Bearer", bearer);
			if(host != null) request.Headers.Host = host;
			if(forwarded) request.Headers.Add("Forwarded", "for=192.0.2.1");
			using var response = await client.SendAsync(request);
			Assert.Equal(status, response.StatusCode);
			Assert.True(response.Headers.CacheControl?.NoStore);
			if(status != HttpStatusCode.OK) return;
			var json = await response.Content.ReadFromJsonAsync<JsonObject>();
			Assert.Equal(agents, json!["maxRunningAgents"]!.GetValue<int>());
			Assert.Equal(models, json["maxConcurrentModelCalls"]!.GetValue<int>());
		}
		var op = security.Token;
		await Check(HttpStatusCode.Forbidden);
		await Check(HttpStatusCode.Forbidden, update, query: "?token=" + op);
		await Check(HttpStatusCode.Forbidden, update, bearer: "outside");
		await Check(HttpStatusCode.Forbidden, update, bearer: pairedToken, host: "paired.example");
		await Check(HttpStatusCode.Forbidden, update, bearer: op, forwarded: true);
		foreach(var invalid in new[] {
			"""{"maxRunningAgents":2}""", """{"maxConcurrentModelCalls":3}""",
			"""{"maxRunningAgents":-1,"maxConcurrentModelCalls":3}""",
			"""{"maxRunningAgents":2,"maxConcurrentModelCalls":1025}""",
			"""{"maxRunningAgents":"2","maxConcurrentModelCalls":3}""",
			"""{"maxRunningAgents":2,"maxConcurrentModelCalls":3,"maxConcurrentModelCalls":0}""",
			"""{"maxRunningAgents":2,"maxConcurrentModelCalls":3,"slots":{}}""",
			update + new string(' ', 512),
		}) await Check(HttpStatusCode.BadRequest, invalid, op);
		using var agent = await Take(manager.Resources.Agents);
		using var model = await Take(manager.Resources.Models);
		var agentWait = Take(manager.Resources.Agents);
		var modelWait = Take(manager.Resources.Models);
		const string drainId = "abcdef0123456789abcdef0123456789";
		Assert.NotNull(manager.Restart.BeginRelease(drainId, 30));
		await Check(HttpStatusCode.ServiceUnavailable, update, op);
		await Check(HttpStatusCode.OK, bearer: op, agents: 1, models: 1);
		Assert.True(manager.Restart.AbortRelease(drainId));
		Assert.False(agentWait.IsCompleted);
		Assert.False(modelWait.IsCompleted);
		var manual = JsonNode.Parse(File.ReadAllText(home.ConfigPath))!.AsObject();
		manual["port"] = 9444;
		manual["futureSetting"] = JsonNode.Parse("""{"example":[1,true]}""");
		manual["mcp"] = JsonNode.Parse("""{"pending":{"command":"/not-started"}}""");
		File.WriteAllText(home.ConfigPath, manual.ToJsonString());
		await Check(HttpStatusCode.OK, update, op, agents: 2, models: 3);
		using var secondAgent = await agentWait.WaitAsync(Deadline);
		using var secondModel = await modelWait.WaitAsync(Deadline);
		var saved = Config.Load(home);
		Assert.Equal((2, 3), (saved.MaxRunningAgents, saved.MaxConcurrentModelCalls));
		Assert.Equal(initial.Model, saved.Model);
		Assert.Equal(1, saved.Slots["build"]);
		Assert.Equal(9444, saved.Port);
		Assert.Equal(initial.Port, manager.Config.Port);
		Assert.Equal("/not-started", saved.Mcp["pending"].Command);
		Assert.Empty(manager.Config.Mcp);
		var afterUpdate = JsonNode.Parse(File.ReadAllText(home.ConfigPath))!.AsObject();
		Assert.True(JsonNode.DeepEquals(manual["futureSetting"], afterUpdate["futureSetting"]));
		var beforeReload = File.ReadAllText(home.ConfigPath);
		manager.ReloadMcpConfig();
		Assert.Equal("/not-started", manager.Config.Mcp["pending"].Command);
		Assert.Equal(beforeReload, File.ReadAllText(home.ConfigPath));
		Assert.Equal(initial.Port, manager.Config.Port);

		File.WriteAllText(home.ConfigPath, """{"invalid":1,"invalid":2}""");
		await Check(HttpStatusCode.InternalServerError, shrink, op);
		Assert.Equal("""{"invalid":1,"invalid":2}""", File.ReadAllText(home.ConfigPath));


		File.Delete(home.ConfigPath);
		Assert.Throws<FileNotFoundException>(() => manager.ReloadMcpConfig());
		Assert.False(File.Exists(home.ConfigPath));
		Directory.CreateDirectory(home.ConfigPath); // Atomic rename cannot replace a directory.
		await Check(HttpStatusCode.InternalServerError, shrink, op);
		await Check(HttpStatusCode.OK, bearer: op, agents: 2, models: 3);
		using var thirdModel = await Take(manager.Resources.Models).WaitAsync(Deadline);
		secondAgent.Dispose();
		using var replacementAgent = await Take(manager.Resources.Agents).WaitAsync(Deadline);
	}
}
