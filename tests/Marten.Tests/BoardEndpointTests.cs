using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Board;
using Marten.Projects;
using Marten.Storage;
using Marten.Tools;
using Marten.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Marten.Tests;

public class BoardEndpointTests {
	sealed class App : IAsyncDisposable {
		readonly TempDir dir = new();
		readonly WebApplication app;
		readonly HttpClient client;

		public string ProjectId { get; }
		public AgentManager Manager { get; }
		public Agent? Orchestrator { get; }
		public string PairedToken { get; }
		public string Operator => security.Token;
		public List<string> Events { get; } = [];

		readonly Security security;

		App(WebApplication app, HttpClient client, string projectId, DevicePairing pairing, Security security, AgentManager manager, Agent? orchestrator) {
			this.app = app;
			this.client = client;
			ProjectId = projectId;
			Manager = manager;
			Orchestrator = orchestrator;
			this.security = security;
			PairedToken = pairing.Redeem(pairing.Create()!.Code, "fixture")!;
		}

		public string BoardPath => $"/api/projects/{ProjectId}/board";

		/// <summary>A board over a fixture project; withOrchestrator spawns the project's orchestrator as Marten would.</summary>
		public static async Task<App> Start(bool withOrchestrator = false) {
			var dir = new TempDir();
			var home = new Home(dir.File("home"));
			AgentManager? manager = null;
			var store = new BoardStore(() => manager!);
			manager = new AgentManager(home, new Config(), new FakeBackend(), new ToolRegistry()) { Boards = store };
			string projectId;
			Agent? orchestrator = null;
			if(withOrchestrator) {
				// CreateProject registers the project and starts its orchestrator; nothing is on disk to load.
				var created = manager.CreateProject("fixture", [dir.Path], null, false);
				projectId = created.Project.Info.Id;
				orchestrator = created.Orchestrator;
			} else {
				projectId = Project.Create(home.Projects, "fixture", [dir.Path], null, false).Info.Id;
				manager.LoadAll();
			}
			var builder = WebApplication.CreateSlimBuilder();
			builder.Logging.ClearProviders();
			builder.WebHost.UseUrls("http://127.0.0.1:0");
			builder.Services.ConfigureHttpJsonOptions(o => {
				o.SerializerOptions.PropertyNamingPolicy = JsonIO.Options.PropertyNamingPolicy;
				o.SerializerOptions.DefaultIgnoreCondition = JsonIO.Options.DefaultIgnoreCondition;
				foreach(var converter in JsonIO.Options.Converters) o.SerializerOptions.Converters.Add(converter);
			});
			var app = builder.Build();
			Security? security = null;
			app.UseRouting();
			app.Use(next => ctx => security!.Middleware(next)(ctx));
			app.MapGroup("/api").MapBoard(manager);
			await app.StartAsync();
			var uri = new Uri(app.Urls.Single());
			var pairing = new DevicePairing(home);
			security = new Security(home, new Config { Port = uri.Port, PairingOrigin = "https://paired.example" }) {
				Pairing = pairing, ClientAuth = t => t == "outside" ? t : null,
			};
			var client = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15) };
			var self = new App(app, client, projectId, pairing, security, manager, orchestrator);
			manager.Events += ev => { lock(self.Events) self.Events.Add(JsonIO.Serialize(ev)); };
			return self;
		}

		public async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? json = null, string? bearer = null, string? host = null) {
			using var request = new HttpRequestMessage(method, path);
			if(json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
			if(bearer != null) request.Headers.Authorization = new("Bearer", bearer);
			if(host != null) request.Headers.Host = host;
			return await client.SendAsync(request);
		}

		public Task<HttpResponseMessage> Get(string path, string? bearer) => Send(HttpMethod.Get, path, bearer: bearer);

		public HttpClient Raw => client;

		public async ValueTask DisposeAsync() {
			client.Dispose();
			await app.StopAsync();
			await app.DisposeAsync();
			dir.Dispose();
		}
	}

	static async Task<JsonNode> Body(HttpResponseMessage response) =>
		JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

	static async Task<string> Create(App app, string title) {
		using var response = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", $"{{\"title\":\"{title}\"}}", app.Operator);
		Assert.Equal(HttpStatusCode.Created, response.StatusCode);
		return (await Body(response))["id"]!.GetValue<string>();
	}

	[Fact]
	public async Task WorkRouteTakesKindAndTargetDetachesAndKeepsThePhaseOneShape() {
		await using var app = await App.Start();
		var id = await Create(app, "work by kind");
		var cardPath = app.BoardPath + "/cards/" + id;
		var store = app.Manager.Boards!;
		var version = store.Version(app.ProjectId);

		using(var attached = await app.Send(HttpMethod.Post, cardPath + "/work",
			"""{"kind":"commit","target":" abc1234 ","title":"renderer builds"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, attached.StatusCode);
			var item = Assert.Single((await Body(attached))["work"]!.AsArray())!;
			Assert.Equal("commit", item["kind"]!.GetValue<string>());
			Assert.Equal("abc1234", item["target"]!.GetValue<string>());
			Assert.Equal("renderer builds", item["title"]!.GetValue<string>());
			Assert.Equal(version + 1, store.Version(app.ProjectId));
		}

		// The same kind and target is the same association: the card comes back and nothing is written.
		lock(app.Events) app.Events.Clear();
		using(var again = await app.Send(HttpMethod.Post, cardPath + "/work", """{"kind":"commit","target":"abc1234"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, again.StatusCode);
			Assert.Single((await Body(again))["work"]!.AsArray());
			Assert.Equal(version + 1, store.Version(app.ProjectId));
		}
		lock(app.Events) Assert.Empty(app.Events);

		using(var detached = await app.Send(HttpMethod.Post, cardPath + "/work", """{"kind":"commit","target":"abc1234","detach":true}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, detached.StatusCode);
			Assert.Empty((await Body(detached))["work"]!.AsArray());
			Assert.Equal(version + 2, store.Version(app.ProjectId));
		}
		using(var missing = await app.Send(HttpMethod.Post, cardPath + "/work", """{"kind":"commit","target":"abc1234","detach":true}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, missing.StatusCode);
			Assert.Equal(version + 2, store.Version(app.ProjectId));
		}

		using(var noPair = await app.Send(HttpMethod.Post, cardPath + "/work", """{"detach":true}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.BadRequest, noPair.StatusCode);
			Assert.Contains("kind and target", await noPair.Content.ReadAsStringAsync());
		}
		using(var noWork = await app.Send(HttpMethod.Post, cardPath + "/work", """{}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, noWork.StatusCode);
		using(var unknownKind = await app.Send(HttpMethod.Post, cardPath + "/work", """{"kind":"banana","target":"x"}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, unknownKind.StatusCode);

		// A phase 1 client still attaches, and the row it wrote has no kind and target to detach by.
		using(var legacy = await app.Send(HttpMethod.Post, cardPath + "/work", """{"agentId":"agent-1","task":"build","note":"started"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
			var item = Assert.Single((await Body(legacy))["work"]!.AsArray())!;
			Assert.Equal("agent-1", item["agentId"]!.GetValue<string>());
			Assert.Null(item["kind"]);
		}
		using(var legacyDetach = await app.Send(HttpMethod.Post, cardPath + "/work", """{"kind":"task","target":"build","detach":true}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.BadRequest, legacyDetach.StatusCode);
			Assert.Contains("phase 1", await legacyDetach.Content.ReadAsStringAsync());
		}
		Assert.Single(store.Card(app.ProjectId, id)!.Work);
	}

	[Fact]
	public async Task OnlyOperatorAndPairedCredentialsReachTheBoard() {
		await using var app = await App.Start();
		using(var anonymous = await app.Get(app.BoardPath, null)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
		using(var outside = await app.Get(app.BoardPath, "outside")) Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
		using(var outsideWrite = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", "{\"title\":\"x\"}", "outside"))
			Assert.Equal(HttpStatusCode.Forbidden, outsideWrite.StatusCode);

		using(var paired = await app.Send(HttpMethod.Get, app.BoardPath, bearer: app.PairedToken, host: "paired.example")) {
			Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
			Assert.True(paired.Headers.CacheControl?.NoStore);
		}
		using(var pairedWrite = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", "{\"title\":\"from phone\"}", app.PairedToken, "paired.example"))
			Assert.Equal(HttpStatusCode.Created, pairedWrite.StatusCode);

		using(var op = await app.Get(app.BoardPath, app.Operator)) Assert.Equal(HttpStatusCode.OK, op.StatusCode);
		using(var unpairedHost = await app.Send(HttpMethod.Get, app.BoardPath, bearer: app.PairedToken))
			Assert.Equal(HttpStatusCode.Unauthorized, unpairedHost.StatusCode);
	}

	[Fact]
	public async Task CreateThenReadSummariesAndCardDetail() {
		await using var app = await App.Start();
		using var created = await app.Send(HttpMethod.Post, app.BoardPath + "/cards",
			"""{"title":"Add XFS","description":"why","spec":"how","acceptance":["mounts",{"text":"fsck","state":"met"}],"labels":["fs"],"priority":1}""", app.Operator);
		Assert.Equal(HttpStatusCode.Created, created.StatusCode);
		Assert.NotNull(created.Headers.Location);
		var card = await Body(created);
		var id = card["id"]!.GetValue<string>();
		Assert.Equal("col-backlog", card["columnId"]!.GetValue<string>());
		Assert.Equal(2, card["acceptance"]!.AsArray().Count);

		using var list = await app.Get(app.BoardPath, app.Operator);
		Assert.True(list.Headers.CacheControl?.NoStore);
		var board = await Body(list);
		Assert.Equal(1, board["version"]!.GetValue<int>());
		Assert.Equal(5, board["columns"]!.AsArray().Count);
		var summary = Assert.Single(board["cards"]!.AsArray())!.AsObject();
		Assert.False(summary.ContainsKey("description"));
		Assert.False(summary.ContainsKey("spec"));
		Assert.False(summary.ContainsKey("evidence"));
		Assert.Equal(2, summary["acceptance"]!["total"]!.GetValue<int>());
		Assert.Equal(1, summary["acceptance"]!["met"]!.GetValue<int>());
		Assert.Equal(0, summary["blockingDecisions"]!.GetValue<int>());
		Assert.Empty(summary["dependencies"]!.AsArray());

		using var detail = await app.Get(app.BoardPath + "/cards/" + id, app.Operator);
		var full = await Body(detail);
		Assert.Equal("why", full["description"]!.GetValue<string>());
		Assert.Single(full["history"]!.AsArray());
		Assert.Equal("card.create", full["history"]![0]!["action"]!.GetValue<string>());

		using var missing = await app.Get(app.BoardPath + "/cards/c-missing", app.Operator);
		Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
		using var missingProject = await app.Get("/api/projects/no-such-project/board", app.Operator);
		Assert.Equal(HttpStatusCode.NotFound, missingProject.StatusCode);
	}

	[Fact]
	public async Task StaleVersionsConflictAndBadReferencesAreUnprocessable() {
		await using var app = await App.Start();
		var id = await Create(app, "one");
		var cardPath = app.BoardPath + "/cards/" + id;

		using(var stale = await app.Send(HttpMethod.Patch, cardPath, """{"title":"lost","expectedVersion":0}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
			var body = await Body(stale);
			Assert.Equal("board-version", body["error"]!.GetValue<string>());
			Assert.Equal(1, body["version"]!.GetValue<int>());
		}
		using(var unchanged = await app.Get(cardPath, app.Operator))
			Assert.Equal("one", (await Body(unchanged))["title"]!.GetValue<string>());

		using(var patched = await app.Send(HttpMethod.Patch, cardPath, """{"title":"seen","expectedVersion":1}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
			Assert.Equal("seen", (await Body(patched))["title"]!.GetValue<string>());
		}
		DateTimeOffset updatedAt;
		using(var current = await app.Get(cardPath, app.Operator))
			updatedAt = (await Body(current))["updatedAt"]!.GetValue<DateTimeOffset>();
		using(var second = await app.Send(HttpMethod.Patch, cardPath, $"{{\"title\":\"next\",\"expectedUpdatedAt\":\"{updatedAt:O}\"}}", app.Operator))
			Assert.Equal(HttpStatusCode.OK, second.StatusCode);
		using(var staleCard = await app.Send(HttpMethod.Patch, cardPath, $"{{\"title\":\"overwrite\",\"expectedUpdatedAt\":\"{updatedAt:O}\"}}", app.Operator)) {
			Assert.Equal(HttpStatusCode.Conflict, staleCard.StatusCode);
			Assert.Equal(3, (await Body(staleCard))["version"]!.GetValue<int>());
		}

		using(var unknownCard = await app.Send(HttpMethod.Patch, app.BoardPath + "/cards/c-missing", """{"title":"x"}""", app.Operator))
			Assert.Equal(HttpStatusCode.NotFound, unknownCard.StatusCode);
		using(var unknownColumn = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", """{"title":"x","columnId":"col-missing"}""", app.Operator))
			Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownColumn.StatusCode);
		using(var unknownParent = await app.Send(HttpMethod.Patch, cardPath, """{"parentId":"c-missing"}""", app.Operator))
			Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownParent.StatusCode);
		using(var malformed = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", "{", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
		using(var emptyTitle = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", """{"title":"  "}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, emptyTitle.StatusCode);
		using(var unknownDecision = await app.Send(HttpMethod.Post, cardPath + "/decisions/d-missing/answer", """{"text":"yes"}""", app.Operator))
			Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownDecision.StatusCode);
	}

	[Fact]
	public async Task MovesArchiveHistoryAndColumnsTravelOverHttp() {
		await using var app = await App.Start();
		var a = await Create(app, "a");
		var b = await Create(app, "b");
		using(var moved = await app.Send(HttpMethod.Post, app.BoardPath + "/cards/" + b + "/move", """{"columnId":"col-progress"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
			Assert.Equal("col-progress", (await Body(moved))["columnId"]!.GetValue<string>());
		}
		using(var board = await app.Get(app.BoardPath, app.Operator)) {
			var cards = (await Body(board))["cards"]!.AsArray();
			Assert.Equal([a, b], cards.Select(c => c!["id"]!.GetValue<string>()));
		}

		using(var archived = await app.Send(HttpMethod.Post, app.BoardPath + "/cards/" + b + "/archive", """{"archived":true}""", app.Operator))
			Assert.True((await Body(archived))["archived"]!.GetValue<bool>());
		using(var visible = await app.Get(app.BoardPath, app.Operator))
			Assert.Single((await Body(visible))["cards"]!.AsArray());
		using(var all = await app.Get(app.BoardPath + "?includeArchived=true", app.Operator))
			Assert.Equal(2, (await Body(all))["cards"]!.AsArray().Count);

		int seq;
		using(var history = await app.Get(app.BoardPath + "/history?limit=1", app.Operator)) {
			var page = await Body(history);
			var entry = Assert.Single(page["entries"]!.AsArray())!;
			Assert.True(page["hasOlder"]!.GetValue<bool>());
			seq = entry["seq"]!.GetValue<int>();
		}
		using(var older = await app.Get(app.BoardPath + $"/history?limit=50&before={seq}", app.Operator))
			Assert.False((await Body(older))["hasOlder"]!.GetValue<bool>());

		string reviewId;
		using(var column = await app.Send(HttpMethod.Post, app.BoardPath + "/columns", """{"title":"Review","position":0}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, column.StatusCode);
			var board = await Body(column);
			var columns = board["columns"]!.AsArray();
			reviewId = columns[0]!["id"]!.GetValue<string>();
			Assert.Equal("Review", columns[0]!["title"]!.GetValue<string>());
			// A column mutation answers with the same summary board a read would.
			var cards = board["cards"]!.AsArray();
			Assert.Equal([a], cards.Select(c => c!["id"]!.GetValue<string>()));
			Assert.False(cards[0]!.AsObject().ContainsKey("description"));
		}
		using(var renamed = await app.Send(HttpMethod.Patch, app.BoardPath + "/columns/" + reviewId, """{"title":"Code review"}""", app.Operator))
			Assert.Equal("Code review", (await Body(renamed))["columns"]![0]!["title"]!.GetValue<string>());
		using(var deleted = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/" + reviewId, bearer: app.Operator))
			Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

		using(var refused = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/col-backlog", bearer: app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
		using(var emptied = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/col-backlog", """{"targetColumnId":"col-pending"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, emptied.StatusCode);
			var board = await Body(emptied);
			var card = board["cards"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == a)!;
			Assert.Equal("col-pending", card["columnId"]!.GetValue<string>());
		}

		// An archive with no body means archived: true.
		using(var noBody = await app.Send(HttpMethod.Post, app.BoardPath + "/cards/" + a + "/archive", null, app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, noBody.StatusCode);
			Assert.True((await Body(noBody))["archived"]!.GetValue<bool>());
		}
	}

	[Fact]
	public async Task EvidenceWorkDecisionsAndClearingTravelOverHttp() {
		await using var app = await App.Start();
		var id = await Create(app, "tracked");
		var cardPath = app.BoardPath + "/cards/" + id;

		using(var evidence = await app.Send(HttpMethod.Post, cardPath + "/evidence",
			"""{"kind":"commit","target":"abc1234","summary":"boots"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, evidence.StatusCode);
			var item = Assert.Single((await Body(evidence))["evidence"]!.AsArray())!;
			Assert.Equal("commit", item["kind"]!.GetValue<string>());
			Assert.Equal("Sera", item["by"]!.GetValue<string>());
		}
		using(var work = await app.Send(HttpMethod.Post, cardPath + "/work",
			"""{"agentId":"agent-1","task":"build","note":"started"}""", app.Operator))
			Assert.Equal("build", Assert.Single((await Body(work))["work"]!.AsArray())!["task"]!.GetValue<string>());

		string decisionId;
		using(var asked = await app.Send(HttpMethod.Post, cardPath + "/decisions",
			"""{"question":"Ship it?","options":[{"label":"yes"},{"label":"no","description":"later"}],"recommendation":"yes","blocking":true}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, asked.StatusCode);
			var decision = Assert.Single((await Body(asked))["decisions"]!.AsArray())!;
			Assert.Equal("open", decision["state"]!.GetValue<string>());
			Assert.Null(decision["answer"]);
			decisionId = decision["id"]!.GetValue<string>();
		}
		using(var summary = await app.Get(app.BoardPath, app.Operator))
			Assert.Equal(1, (await Body(summary))["cards"]![0]!["blockingDecisions"]!.GetValue<int>());
		using(var answered = await app.Send(HttpMethod.Post, cardPath + $"/decisions/{decisionId}/answer", """{"choice":1,"text":"next week"}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
			var decision = Assert.Single((await Body(answered))["decisions"]!.AsArray())!;
			Assert.Equal("answered", decision["state"]!.GetValue<string>());
			Assert.Equal("no — next week", decision["answer"]!.GetValue<string>());
		}
		using(var twice = await app.Send(HttpMethod.Post, cardPath + $"/decisions/{decisionId}/answer", """{"text":"again"}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, twice.StatusCode);

		using(var cleared = await app.Send(HttpMethod.Patch, cardPath, """{"description":"why","priority":4}""", app.Operator))
			Assert.Equal(4, (await Body(cleared))["priority"]!.GetValue<int>());
		using(var clearedBack = await app.Send(HttpMethod.Patch, cardPath, """{"description":null,"priority":null}""", app.Operator)) {
			var card = await Body(clearedBack);
			Assert.Null(card["description"]);
			Assert.Null(card["priority"]);
		}

		using(var history = await app.Get(app.BoardPath + "/history?card=" + id, app.Operator)) {
			var actions = (await Body(history))["entries"]!.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
			Assert.Equal(["card.update", "card.update", "decision.answer", "decision.ask", "work.attach", "evidence.add", "card.create"], actions);
			Assert.All((await Body(history))["entries"]!.AsArray(), e => Assert.Equal(id, e!["cardId"]!.GetValue<string>()));
		}
		using(var filtered = await app.Get(app.BoardPath + "?column=col-done", app.Operator))
			Assert.Empty((await Body(filtered))["cards"]!.AsArray());
		using(var byLabel = await app.Get(app.BoardPath + "?label=missing", app.Operator))
			Assert.Empty((await Body(byLabel))["cards"]!.AsArray());

		// The card's column is a mutable card field, so a patch can carry it.
		using(var byPatch = await app.Send(HttpMethod.Patch, cardPath, """{"columnId":"col-done"}""", app.Operator))
			Assert.Equal("col-done", (await Body(byPatch))["columnId"]!.GetValue<string>());
		using(var done = await app.Get(app.BoardPath + "?column=col-done", app.Operator))
			Assert.Single((await Body(done))["cards"]!.AsArray());
	}

	[Fact]
	public async Task AcceptedMutationsPublishOneBoardEventAndNoOpsPublishNone() {
		await using var app = await App.Start();
		var id = await Create(app, "a");
		lock(app.Events) app.Events.Clear();

		using(var same = await app.Send(HttpMethod.Patch, app.BoardPath + "/cards/" + id, """{"title":"a"}""", app.Operator))
			Assert.Equal(HttpStatusCode.OK, same.StatusCode);
		lock(app.Events) Assert.Empty(app.Events);

		using(var changed = await app.Send(HttpMethod.Patch, app.BoardPath + "/cards/" + id, """{"title":"b"}""", app.Operator))
			Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
		string eventJson;
		lock(app.Events) eventJson = Assert.Single(app.Events);
		var published = JsonNode.Parse(eventJson)!;
		Assert.Equal("board", published["type"]!.GetValue<string>());
		Assert.Equal(app.ProjectId, published["projectId"]!.GetValue<string>());
		Assert.Equal(2, published["version"]!.GetValue<int>());
	}

	[Fact]
	public async Task MalformedAndOversizedDeleteBodiesAreBadRequests() {
		await using var app = await App.Start();
		using var created = await app.Send(HttpMethod.Post, app.BoardPath + "/columns", """{"title":"Review"}""", app.Operator);
		var id = (await Body(created))["columns"]!.AsArray()[^1]!["id"]!.GetValue<string>();

		using(var malformed = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/" + id, "{", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
		using(var huge = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/" + id, new string(' ', 70 * 1024), app.Operator)) {
			Assert.Equal(HttpStatusCode.BadRequest, huge.StatusCode);
			Assert.Contains("too large", (await Body(huge))["detail"]!.GetValue<string>());
		}
		// A chunked body carries no Content-Length, so the cap has to count the bytes it reads.
		using(var chunked = new HttpRequestMessage(HttpMethod.Delete, app.BoardPath + "/columns/" + id)) {
			chunked.Headers.Authorization = new("Bearer", app.Operator);
			chunked.Content = new StringContent(new string(' ', 70 * 1024), Encoding.UTF8, "application/json");
			chunked.Headers.TransferEncodingChunked = true;
			using var oversized = await app.Raw.SendAsync(chunked);
			Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
			Assert.Contains("too large", (await Body(oversized))["detail"]!.GetValue<string>());
		}
		using(var accepted = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/" + id, bearer: app.Operator))
			Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
	}

	[Fact]
	public async Task WrongAcceptanceTokenKindsAreBadRequests() {
		await using var app = await App.Start();
		using(var text = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", """{"title":"x","acceptance":[{"text":123}]}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, text.StatusCode);
		using(var state = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", """{"title":"x","acceptance":[{"state":true}]}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, state.StatusCode);
		using(var scalar = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", """{"title":"x","acceptance":[123]}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, scalar.StatusCode);
		using(var nested = await app.Send(HttpMethod.Post, app.BoardPath + "/cards", """{"title":"x","acceptance":[{"text":{}}]}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, nested.StatusCode);

		var id = await Create(app, "ok");
		using(var patched = await app.Send(HttpMethod.Patch, app.BoardPath + "/cards/" + id, """{"acceptance":[{"text":456}]}""", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, patched.StatusCode);

		using(var good = await app.Send(HttpMethod.Post, app.BoardPath + "/cards",
			"""{"title":"y","acceptance":["plain",{"text":"object","state":"met"}]}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.Created, good.StatusCode);
			var acceptance = (await Body(good))["acceptance"]!.AsArray();
			Assert.Equal(2, acceptance.Count);
			Assert.Equal("plain", acceptance[0]!["text"]!.GetValue<string>());
			Assert.Equal("object", acceptance[1]!["text"]!.GetValue<string>());
			Assert.Equal("met", acceptance[1]!["state"]!.GetValue<string>());
		}
	}

	[Fact]
	public async Task CardMessagesTravelOverHttpAndPublishOneEventEach() {
		await using var app = await App.Start();
		var id = await Create(app, "Renderer");
		var path = app.BoardPath + $"/cards/{id}/messages";

		using(var anonymous = await app.Get(path, null)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
		using(var outside = await app.Get(path, "outside")) Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
		using(var outsideWrite = await app.Send(HttpMethod.Post, path, "{\"text\":\"x\"}", "outside"))
			Assert.Equal(HttpStatusCode.Forbidden, outsideWrite.StatusCode);

		using(var empty = await app.Get(path, app.Operator)) {
			Assert.True(empty.Headers.CacheControl?.NoStore);
			var page = await Body(empty);
			Assert.Empty(page["messages"]!.AsArray());
			Assert.Equal(0, page["lastSeq"]!.GetValue<int>());
			Assert.False(page["hasOlder"]!.GetValue<bool>());
		}

		lock(app.Events) app.Events.Clear();
		using(var posted = await app.Send(HttpMethod.Post, path, """{"text":"  Can you land this?  "}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
			var message = await Body(posted);
			Assert.Equal(1, message["seq"]!.GetValue<int>());
			Assert.Equal("sera", message["role"]!.GetValue<string>());
			Assert.Equal("Sera", message["author"]!.GetValue<string>());
			Assert.Equal("Can you land this?", message["text"]!.GetValue<string>());
		}
		lock(app.Events) {
			var published = JsonNode.Parse(Assert.Single(app.Events, e => e.Contains("card-message")))!;
			Assert.Equal("card-message", published["type"]!.GetValue<string>());
			Assert.Equal(app.ProjectId, published["projectId"]!.GetValue<string>());
			Assert.Equal(id, published["cardId"]!.GetValue<string>());
			Assert.Equal(1, published["seq"]!.GetValue<int>());
		}

		using(var paired = await app.Send(HttpMethod.Post, path, """{"text":"from the phone"}""", app.PairedToken, "paired.example"))
			Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
		using(var read = await app.Get(path + "?limit=1", app.Operator)) {
			var page = await Body(read);
			Assert.Equal("from the phone", Assert.Single(page["messages"]!.AsArray())!["text"]!.GetValue<string>());
			Assert.Equal(2, page["lastSeq"]!.GetValue<int>());
			Assert.True(page["hasOlder"]!.GetValue<bool>());
		}
		using(var tail = await app.Get(path + "?after=2", app.Operator)) {
			Assert.Empty((await Body(tail))["messages"]!.AsArray());
		}
		using(var olderPage = await app.Get(path + "?before=2&limit=1", app.Operator)) {
			var page = await Body(olderPage);
			Assert.Equal("Can you land this?", Assert.Single(page["messages"]!.AsArray())!["text"]!.GetValue<string>());
			Assert.Equal(2, page["lastSeq"]!.GetValue<int>());
			Assert.False(page["hasOlder"]!.GetValue<bool>());
		}

		// Chat is not a board mutation: the version stands and no board event was published for the messages.
		Assert.Equal(1, app.Manager.Boards!.Version(app.ProjectId));
		using(var board = await app.Get(app.BoardPath, app.Operator)) Assert.Equal(1, (await Body(board))["version"]!.GetValue<int>());

		using(var unknown = await app.Get(app.BoardPath + "/cards/c-missing/messages", app.Operator))
			Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
		using(var unknownWrite = await app.Send(HttpMethod.Post, app.BoardPath + "/cards/c-missing/messages", "{\"text\":\"x\"}", app.Operator))
			Assert.Equal(HttpStatusCode.NotFound, unknownWrite.StatusCode);
		using(var emptyText = await app.Send(HttpMethod.Post, path, "{\"text\":\"   \"}", app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, emptyText.StatusCode);
		using(var noBody = await app.Send(HttpMethod.Post, path, null, app.Operator))
			Assert.Equal(HttpStatusCode.BadRequest, noBody.StatusCode);
		using(var oversized = await app.Send(HttpMethod.Post, path, JsonSerializer.Serialize(new { text = new string('x', BoardStore.ThreadTextMax + 1) }), app.Operator)) {
			Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
			Assert.Contains("8,192", (await Body(oversized))["detail"]!.GetValue<string>());
		}
	}

	[Fact]
	public async Task PostingAMessageWakesTheProjectsOrchestratorWithTheCard() {
		await using var app = await App.Start(withOrchestrator: true);
		var orchestrator = app.Orchestrator!;
		var id = await Create(app, "Renderer");
		Assert.DoesNotContain(orchestrator.Transcript.Entries, e => e.Kind == EntryKind.Message);

		using(var posted = await app.Send(HttpMethod.Post, app.BoardPath + $"/cards/{id}/messages", """{"text":"Can you land this today?"}""", app.Operator))
			Assert.Equal(HttpStatusCode.OK, posted.StatusCode);

		await Wait.Until(() => orchestrator.Transcript.Entries.Any(e => e.Kind == EntryKind.Message && e.Text!.Contains("card_reply")));
		var wake = orchestrator.Transcript.Entries.First(e => e.Kind == EntryKind.Message);
		Assert.Equal("Sera", wake.From);
		Assert.Contains(id, wake.Text);
		Assert.Contains("Renderer", wake.Text);
		Assert.Contains("Backlog", wake.Text);
		Assert.Contains("Can you land this today?", wake.Text);
		Assert.Contains("card_reply", wake.Text);
	}

	[Fact]
	public async Task AMessageIsStillTheRecordWhenTheOrchestratorIsPausedOrClosed() {
		await using var paused = await App.Start(withOrchestrator: true);
		paused.Manager.SetPausedAll(true);
		var id = await Create(paused, "quiet");
		using(var posted = await paused.Send(HttpMethod.Post, paused.BoardPath + $"/cards/{id}/messages", """{"text":"while paused"}""", paused.Operator))
			Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
		Assert.Equal(1, paused.Orchestrator!.PendingCount);
		using(var read = await paused.Get(paused.BoardPath + $"/cards/{id}/messages", paused.Operator))
			Assert.Equal("while paused", Assert.Single((await Body(read))["messages"]!.AsArray())!["text"]!.GetValue<string>());

		await using var closed = await App.Start(withOrchestrator: true);
		var closedId = await Create(closed, "closed card");
		closed.Orchestrator!.SetClosed(true);
		using(var posted = await closed.Send(HttpMethod.Post, closed.BoardPath + $"/cards/{closedId}/messages", """{"text":"nobody home"}""", closed.Operator)) {
			Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
			Assert.Equal(1, (await Body(posted))["seq"]!.GetValue<int>());
		}
		// A closed orchestrator stays closed rather than being reopened by a card message.
		Assert.True(closed.Orchestrator!.Info.Closed);
		Assert.Equal(0, closed.Orchestrator.PendingCount);
		using(var read = await closed.Get(closed.BoardPath + $"/cards/{closedId}/messages", closed.Operator))
			Assert.Equal("nobody home", Assert.Single((await Body(read))["messages"]!.AsArray())!["text"]!.GetValue<string>());
	}

	[Fact]
	public async Task ColumnMutationsHonourVersionsAndEchoArchivedCards() {
		await using var app = await App.Start();
		var card = await Create(app, "kept");
		using(var archived = await app.Send(HttpMethod.Post, app.BoardPath + "/cards/" + card + "/archive", """{"archived":true}""", app.Operator))
			Assert.Equal(HttpStatusCode.OK, archived.StatusCode);

		string review;
		int version;
		using(var column = await app.Send(HttpMethod.Post, app.BoardPath + "/columns?includeArchived=true", """{"title":"Review"}""", app.Operator)) {
			var board = await Body(column);
			Assert.Equal([card], board["cards"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
			review = board["columns"]!.AsArray()[^1]!["id"]!.GetValue<string>();
			version = board["version"]!.GetValue<int>();
		}
		using(var hidden = await app.Send(HttpMethod.Patch, app.BoardPath + "/columns/" + review, """{"title":"Code review"}""", app.Operator)) {
			var board = await Body(hidden);
			Assert.Empty(board["cards"]!.AsArray());
			version = board["version"]!.GetValue<int>();
		}
		using(var shown = await app.Send(HttpMethod.Patch, app.BoardPath + "/columns/" + review + "?includeArchived=true", """{"title":"Review again"}""", app.Operator)) {
			Assert.Equal([card], (await Body(shown))["cards"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
			version = (await Body(shown))["version"]!.GetValue<int>();
		}

		using(var stalePatch = await app.Send(HttpMethod.Patch, app.BoardPath + "/columns/" + review, """{"title":"stale","expectedVersion":0}""", app.Operator)) {
			Assert.Equal(HttpStatusCode.Conflict, stalePatch.StatusCode);
			var body = await Body(stalePatch);
			Assert.Equal("board-version", body["error"]!.GetValue<string>());
			Assert.Equal(version, body["version"]!.GetValue<int>());
		}
		using(var staleMove = await app.Send(HttpMethod.Post, app.BoardPath + "/columns/" + review + "/move", """{"position":0,"expectedVersion":0}""", app.Operator))
			Assert.Equal(HttpStatusCode.Conflict, staleMove.StatusCode);
		using(var staleDelete = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/" + review, """{"expectedVersion":0}""", app.Operator))
			Assert.Equal(HttpStatusCode.Conflict, staleDelete.StatusCode);

		using(var moved = await app.Send(HttpMethod.Post, app.BoardPath + "/columns/" + review + "/move?includeArchived=true",
			$"{{\"position\":0,\"expectedVersion\":{version}}}", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
			var board = await Body(moved);
			Assert.Equal([card], board["cards"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
			version = board["version"]!.GetValue<int>();
		}
		using(var deleted = await app.Send(HttpMethod.Delete, app.BoardPath + "/columns/" + review + "?includeArchived=true",
			$"{{\"expectedVersion\":{version}}}", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
			Assert.Equal([card], (await Body(deleted))["cards"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()));
		}
	}

	[Fact]
	public async Task CardDetailResolvesTaskTitlesAndLeavesTheStoredItemsAlone() {
		await using var app = await App.Start(withOrchestrator: true);
		var orchestrator = app.Orchestrator!;
		var task = orchestrator.AddTask("Render the summaries", "test");
		var second = orchestrator.AddTask("Second task", "test");
		var id = await Create(app, "work titles");
		var cardPath = app.BoardPath + "/cards/" + id;

		// A card_work task item whose owner and task both still exist, and the same route's response carries the title.
		using(var named = await app.Send(HttpMethod.Post, cardPath + "/work",
			$"{{\"kind\":\"task\",\"target\":\"{task.Id}\",\"agentId\":\"{orchestrator.Info.Id}\"}}", app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, named.StatusCode);
			Assert.Equal("Render the summaries", Assert.Single((await Body(named))["work"]!.AsArray())!["taskTitle"]!.GetValue<string>());
		}
		// The second task exists but its named owner does not.
		using(var unknownAgent = await app.Send(HttpMethod.Post, cardPath + "/work",
			$"{{\"kind\":\"task\",\"target\":\"{second.Id}\",\"agentId\":\"agent-gone\"}}", app.Operator))
			Assert.Equal(HttpStatusCode.OK, unknownAgent.StatusCode);
		// The owner exists but names a task that was never there (the same is true of a deleted one: it is simply gone).
		using(var unknownTask = await app.Send(HttpMethod.Post, cardPath + "/work",
			$"{{\"kind\":\"task\",\"target\":\"999\",\"agentId\":\"{orchestrator.Info.Id}\"}}", app.Operator))
			Assert.Equal(HttpStatusCode.OK, unknownTask.StatusCode);
		// The phase 1 shape names the same task with an agent, a task and a note, and resolves the same way.
		using(var legacy = await app.Send(HttpMethod.Post, cardPath + "/work",
			$"{{\"agentId\":\"{orchestrator.Info.Id}\",\"task\":\"{task.Id}\",\"note\":\"phase one\"}}", app.Operator))
			Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);

		using(var read = await app.Get(cardPath, app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, read.StatusCode);
			var work = (await Body(read))["work"]!.AsArray();
			Assert.Equal(4, work.Count);
			Assert.Equal("Render the summaries", work[0]!["taskTitle"]!.GetValue<string>());
			Assert.False(work[1]!.AsObject().ContainsKey("taskTitle"));
			Assert.False(work[2]!.AsObject().ContainsKey("taskTitle"));
			Assert.Equal("Render the summaries", work[3]!["taskTitle"]!.GetValue<string>());
			// An unresolved item keeps its own shape, note included.
			Assert.Equal("phase one", work[3]!["note"]!.GetValue<string>());
			Assert.Equal(second.Id.ToString(), work[1]!["target"]!.GetValue<string>());
		}

		// The title is served, never stored: the card's items keep their shape and board.json carries no title field.
		var stored = app.Manager.Boards!.Card(app.ProjectId, id)!;
		Assert.All(stored.Work, item => Assert.Null(item.TaskTitle));
		var board = File.ReadAllText(Path.Combine(app.Manager.GetProject(app.ProjectId)!.Directory, "board", "board.json"));
		Assert.DoesNotContain("taskTitle", board);
	}

	[Fact]
	public async Task CardDetailResolvesAgentStatusAndLeavesTheStoredBoardAlone() {
		await using var app = await App.Start(withOrchestrator: true);
		app.Manager.SetPausedAll(true); // No agent runs a turn, so a status is only what the test puts there.
		var orchestrator = app.Orchestrator!;
		orchestrator.AddTask("Render the summaries", "test");
		var finished = app.Manager.SpawnTask(orchestrator, "finished", false, null, null);
		finished.UpdateTask(finished.AddTask("Already done", "test").Id, TaskState.Done, "done");
		var closed = app.Manager.SpawnTask(orchestrator, "closed", false, null, null);
		closed.SetClosed(true);
		// A status line that is not just the status word, served as the detail.
		orchestrator.SetCommandSlotWait("dotnet build");

		var id = await Create(app, "agent status");
		var cardPath = app.BoardPath + "/cards/" + id;
		// Each attach answers with the card as served, so the newest item is the one just attached.
		async Task<JsonObject> Attached(string agentId) {
			using var response = await app.Send(HttpMethod.Post, cardPath + "/work", $"{{\"kind\":\"agent\",\"target\":\"{agentId}\"}}", app.Operator);
			Assert.Equal(HttpStatusCode.OK, response.StatusCode);
			return (await Body(response))["work"]!.AsArray()[^1]!.AsObject();
		}

		// An agent on a task: its live status, its status line and the task it is on, on the route's own response.
		var onTask = (await Attached(orchestrator.Info.Id))["agentStatus"]!.AsObject();
		Assert.Equal("waiting_for_slot", onTask["status"]!.GetValue<string>());
		Assert.Equal("Command slot: dotnet build", onTask["detail"]!.GetValue<string>());
		Assert.Equal("Render the summaries", onTask["task"]!.GetValue<string>());
		// An agent with nothing open has a status and no task; an unknown or closed one has no status at all.
		var idle = (await Attached(finished.Info.Id))["agentStatus"]!.AsObject();
		Assert.Equal("idle", idle["status"]!.GetValue<string>());
		Assert.False(idle.ContainsKey("detail"));
		Assert.False(idle.ContainsKey("task"));
		Assert.False((await Attached("agent-gone")).ContainsKey("agentStatus"));
		Assert.False((await Attached(closed.Info.Id)).ContainsKey("agentStatus"));

		var boardFile = Path.Combine(app.Manager.GetProject(app.ProjectId)!.Directory, "board", "board.json");
		var before = File.ReadAllText(boardFile);
		var version = app.Manager.Boards!.Version(app.ProjectId);
		using(var read = await app.Get(cardPath, app.Operator)) {
			Assert.Equal(HttpStatusCode.OK, read.StatusCode);
			var work = (await Body(read))["work"]!.AsArray();
			Assert.Equal(4, work.Count);
			Assert.Equal("waiting_for_slot", work[0]!["agentStatus"]!["status"]!.GetValue<string>());
			Assert.Equal("Render the summaries", work[0]!["agentStatus"]!["task"]!.GetValue<string>());
			Assert.Equal("idle", work[1]!["agentStatus"]!["status"]!.GetValue<string>());
			Assert.False(work[2]!.AsObject().ContainsKey("agentStatus"));
			Assert.False(work[3]!.AsObject().ContainsKey("agentStatus"));
		}
		// Reading a card never writes one, and the status is never among the fields stored.
		Assert.Equal(before, File.ReadAllText(boardFile));
		Assert.Equal(version, app.Manager.Boards!.Version(app.ProjectId));
		Assert.All(app.Manager.Boards!.Card(app.ProjectId, id)!.Work, item => Assert.Null(item.AgentStatus));

		using(var patched = await app.Send(HttpMethod.Patch, cardPath, """{"progress":"still going"}""", app.Operator))
			Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
		Assert.DoesNotContain("agentStatus", File.ReadAllText(boardFile));
	}
}
