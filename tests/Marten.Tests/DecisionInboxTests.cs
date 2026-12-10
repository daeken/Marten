using System.Net;
using System.Text;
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

/// <summary>The phase 2c decision inbox: one read across every project, and the answer's event and wake.</summary>
public class DecisionInboxTests {
	sealed class App : IAsyncDisposable {
		readonly TempDir dir;
		readonly WebApplication app;
		readonly HttpClient client;
		readonly Home home;
		readonly Security security;

		public AgentManager Manager { get; }
		public BoardStore Store { get; }
		public string PairedToken { get; }
		public string Operator => security.Token;
		public List<string> Events { get; } = [];

		App(TempDir dir, WebApplication app, HttpClient client, Home home, Security security, AgentManager manager,
			DevicePairing pairing) {
			this.dir = dir;
			this.app = app;
			this.client = client;
			this.home = home;
			this.security = security;
			Manager = manager;
			Store = manager.Boards!;
			PairedToken = pairing.Redeem(pairing.Create()!.Code, "fixture")!;
		}

		public static async Task<App> Start() {
			var dir = new TempDir();
			var home = new Home(dir.File("home"));
			AgentManager? manager = null;
			var store = new BoardStore(() => manager!);
			manager = new AgentManager(home, new Config(), new FakeBackend(), new ToolRegistry()) { Boards = store };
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
			app.MapGroup("/api").MapDecisions(manager);
			await app.StartAsync();
			var uri = new Uri(app.Urls.Single());
			var pairing = new DevicePairing(home);
			security = new Security(home, new Config { Port = uri.Port, PairingOrigin = "https://paired.example" }) {
				Pairing = pairing, ClientAuth = t => t == "outside" ? t : null,
			};
			var client = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15) };
			var self = new App(dir, app, client, home, security, manager, pairing);
			manager.Events += ev => { lock(self.Events) self.Events.Add(JsonIO.Serialize(ev)); };
			return self;
		}

		/// <summary>
		/// A project addressed to nobody, the shape a project has before an orchestrator exists. Plain projects go in
		/// before an orchestrated one, because LoadAll re-reads every agent from disk.
		/// </summary>
		public string Project(string name) {
			var project = Marten.Projects.Project.Create(home.Projects, name, [dir.Path], null, false);
			Manager.LoadAll();
			return project.Info.Id;
		}

		/// <summary>Spawns a project's orchestrator, as creating a project does.</summary>
		public string OrchestratedProject(string name) {
			Manager.LoadAll();
			return Manager.CreateProject(name, [dir.Path], null, false).Project.Info.Id;
		}

		public Agent Orchestrator(string projectId) => Manager.Get(Manager.GetProject(projectId)!.Info.OrchestratorId!)!;

		public HttpClient Raw => client;

		public string BoardDir(string projectId) => Path.Combine(home.Projects, projectId, "board");

		public string Card(string projectId, string title) =>
			Store.CreateCard(projectId, new CardCreate { Title = title }, "Sera").Id;

		public string Ask(string projectId, string cardId, string question, bool blocking = false,
			string? context = null, string? recommendation = null, params (string Label, string? Description)[] options) {
			List<DecisionOption> choices = options.Length == 0
				? [new DecisionOption { Label = "yes" }]
				: options.Select(o => new DecisionOption { Label = o.Label, Description = o.Description }).ToList();
			var card = Store.AskDecision(projectId, cardId, new DecisionAsk {
				Question = question, Blocking = blocking, Context = context, Recommendation = recommendation, Options = choices,
			}, "Sera");
			return card.Decisions[^1].Id;
		}

		public async Task<HttpResponseMessage> Get(string path, string? bearer) {
			using var request = new HttpRequestMessage(HttpMethod.Get, path);
			if(bearer != null) request.Headers.Authorization = new("Bearer", bearer);
			return await client.SendAsync(request);
		}

		public async Task<HttpResponseMessage> Answer(string projectId, string cardId, string decisionId, string body) {
			using var request = new HttpRequestMessage(HttpMethod.Post,
				$"/api/projects/{projectId}/board/cards/{cardId}/decisions/{decisionId}/answer") {
				Content = new StringContent(body, Encoding.UTF8, "application/json"),
			};
			request.Headers.Authorization = new("Bearer", Operator);
			return await client.SendAsync(request);
		}

		public List<string> DecisionEvents() {
			lock(Events) return Events.Where(e => JsonNode.Parse(e)?["type"]?.GetValue<string>() == "decision-answered").ToList();
		}

		public void ClearEvents() { lock(Events) Events.Clear(); }

		public async ValueTask DisposeAsync() {
			client.Dispose();
			await app.StopAsync();
			await app.DisposeAsync();
			dir.Dispose();
		}
	}

	static async Task<JsonArray> List(App app, string query = "") {
		using var response = await app.Get("/api/decisions" + query, app.Operator);
		Assert.Equal(HttpStatusCode.OK, response.StatusCode);
		Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
		return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray();
	}

	static string Id(JsonNode? node) => node!["decisionId"]!.GetValue<string>();

	[Fact]
	public async Task TheInboxServesOpenDecisionsInTheDocumentedShapeAndAnsweredOnesLeave() {
		await using var app = await App.Start();
		var project = app.Project("renderer");
		var card = app.Card(project, "Ship the renderer");
		var decision = app.Ask(project, card, "Which renderer first?", blocking: true, context: "two candidates",
			recommendation: "the cheap one", options: [("gl", "OpenGL today"), ("mtl", "Metal today")]);

		var item = Assert.Single(await List(app))!;
		Assert.Equal(project, item["projectId"]!.GetValue<string>());
		Assert.Equal("renderer", item["projectName"]!.GetValue<string>());
		Assert.Empty(item["projectLabels"]!.AsArray());
		Assert.Equal(card, item["cardId"]!.GetValue<string>());
		Assert.Equal("Ship the renderer", item["cardTitle"]!.GetValue<string>());
		Assert.Equal("col-backlog", item["columnId"]!.GetValue<string>());
		Assert.Equal(decision, Id(item));
		Assert.Equal("Which renderer first?", item["question"]!.GetValue<string>());
		Assert.Equal("two candidates", item["context"]!.GetValue<string>());
		Assert.Equal("the cheap one", item["recommendation"]!.GetValue<string>());
		Assert.True(item["blocking"]!.GetValue<bool>());
		var options = item["options"]!.AsArray();
		Assert.Equal(2, options.Count);
		Assert.Equal("gl", options[0]!["label"]!.GetValue<string>());
		Assert.Equal("OpenGL today", options[0]!["description"]!.GetValue<string>());
		Assert.Equal("mtl", options[1]!["label"]!.GetValue<string>());
		Assert.Equal("Metal today", options[1]!["description"]!.GetValue<string>());
		Assert.True(DateTimeOffset.TryParse(item["at"]!.GetValue<string>(), out _));

		// Answering is the card's own route and the answer leaves the inbox because it is no longer open.
		using(var answered = await app.Answer(project, card, decision, """{"choice":1}""")) {
			Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
			var kept = Assert.Single((await Body(answered))["decisions"]!.AsArray())!;
			Assert.Equal(BoardStates.Answered, kept["state"]!.GetValue<string>());
			Assert.Equal("mtl", kept["answer"]!.GetValue<string>());
		}
		Assert.Empty(await List(app));
		Assert.Equal("mtl", Assert.Single(app.Store.Card(project, card)!.Decisions).Answer);
	}

	[Fact]
	public async Task BlockingDecisionsComeFirstThenTheOldest() {
		await using var app = await App.Start();
		var project = app.Project("ordering");
		var card = app.Card(project, "ordered");
		var oldest = app.Ask(project, card, "oldest, not blocking");
		var middle = app.Ask(project, card, "middle, not blocking");
		var urgent = app.Ask(project, card, "newest, blocking", blocking: true);

		Assert.Equal([urgent, oldest, middle], (await List(app)).Select(Id));
		Assert.Equal([true, false, false], (await List(app)).Select(item => item!["blocking"]!.GetValue<bool>()));
	}

	[Fact]
	public async Task TheInboxCrossesProjectsAndNarrowsByProjectAndLimit() {
		await using var app = await App.Start();
		var first = app.Project("first project");
		var second = app.Project("second project");
		var firstCard = app.Card(first, "one");
		var secondCard = app.Card(second, "two");
		var older = app.Ask(first, firstCard, "older question");
		var blocking = app.Ask(first, firstCard, "blocking question", blocking: true);
		var newest = app.Ask(second, secondCard, "newest question");

		var all = await List(app);
		Assert.Equal([blocking, older, newest], all.Select(Id));
		Assert.Equal([first, first, second], all.Select(item => item!["projectId"]!.GetValue<string>()));
		Assert.Equal(["first project", "first project", "second project"],
			all.Select(item => item!["projectName"]!.GetValue<string>()));

		Assert.Equal([newest], (await List(app, $"?projectId={second}")).Select(Id));
		Assert.Equal([blocking, older], (await List(app, $"?projectId={first}")).Select(Id));

		// The limit selects the newest decisions before the reading order puts the blocking one first.
		Assert.Equal([blocking, newest], (await List(app, "?limit=2")).Select(Id));
		Assert.Equal([newest], (await List(app, "?limit=1")).Select(Id));
		Assert.Equal(3, (await List(app, "?limit=10000")).Count);

		using var unknown = await app.Get("/api/decisions?projectId=no-such-project", app.Operator);
		Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
	}

	[Fact]
	public async Task AProjectWithoutABoardIsSkippedAndADamagedOneNeverFailsTheInbox() {
		await using var app = await App.Start();
		var good = app.Project("good");
		var bare = app.Project("bare");
		var broken = app.Project("broken");
		var decision = app.Ask(good, app.Card(good, "fine"), "still asked?");
		var version = app.Store.Version(good);
		Directory.CreateDirectory(app.BoardDir(broken));
		var damaged = "{\"cards\": [";
		File.WriteAllText(Path.Combine(app.BoardDir(broken), "board.json"), damaged);

		Assert.Equal([decision], (await List(app)).Select(Id));
		Assert.Empty(await List(app, $"?projectId={bare}"));
		Assert.Empty(await List(app, $"?projectId={broken}"));

		// A read never writes: no board appears for a project without one, the good board keeps its version, and the
		// damaged file is left exactly as it was rather than being repaired or replaced.
		Assert.False(Directory.Exists(app.BoardDir(bare)));
		Assert.Equal(version, app.Store.Version(good));
		Assert.Equal(damaged, File.ReadAllText(Path.Combine(app.BoardDir(broken), "board.json")));
	}

	[Fact]
	public async Task TheInboxRefusesAnonymousCallersAndServesPairedOnes() {
		await using var app = await App.Start();
		var project = app.Project("quiet");
		app.Ask(project, app.Card(project, "quiet card"), "who may read?");

		using(var anonymous = await app.Get("/api/decisions", null))
			Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
		using(var outside = await app.Get("/api/decisions", "outside"))
			Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
		using(var wrong = await app.Get("/api/decisions", "not-a-token"))
			Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

		using var request = new HttpRequestMessage(HttpMethod.Get, "/api/decisions");
		request.Headers.Authorization = new("Bearer", app.PairedToken);
		request.Headers.Host = "paired.example";
		using var paired = await app.Raw.SendAsync(request);
		Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
		Assert.Single(JsonNode.Parse(await paired.Content.ReadAsStringAsync())!.AsArray());
	}

	[Fact]
	public async Task AnsweringPublishesOneEventAndWakesTheOrchestratorWithTheChosenLabel() {
		await using var app = await App.Start();
		var project = app.OrchestratedProject("renderer");
		var orchestrator = app.Orchestrator(project);
		var card = app.Card(project, "Ship the renderer");
		var decision = app.Ask(project, card, "Ship it today?", blocking: true, options: [("yes", "ship now"), ("no", "wait")]);
		app.ClearEvents();
		Assert.DoesNotContain(orchestrator.Transcript.Entries, e => e.Kind == EntryKind.Message);

		using(var answered = await app.Answer(project, card, decision, """{"choice":1}"""))
			Assert.Equal(HttpStatusCode.OK, answered.StatusCode);

		var published = JsonNode.Parse(Assert.Single(app.DecisionEvents()))!;
		Assert.Equal("decision-answered", published["type"]!.GetValue<string>());
		Assert.Equal(project, published["projectId"]!.GetValue<string>());
		Assert.Equal(card, published["cardId"]!.GetValue<string>());
		Assert.Equal(decision, published["decisionId"]!.GetValue<string>());

		await Wait.Until(() => orchestrator.Transcript.Entries.Any(e => e.Kind == EntryKind.Message && e.Text!.Contains("Chosen: no")));
		var wake = orchestrator.Transcript.Entries.First(e => e.Kind == EntryKind.Message);
		Assert.Equal("Sera", wake.From);
		Assert.Contains(card, wake.Text);
		Assert.Contains("Ship the renderer", wake.Text);
		Assert.Contains("Ship it today?", wake.Text);
		Assert.Contains("Chosen: no", wake.Text);
		Assert.Contains("blocking", wake.Text);

		// An answered decision is answered once: no second event and no second wake.
		using(var again = await app.Answer(project, card, decision, """{"choice":0}"""))
			Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
		Assert.Single(app.DecisionEvents());
		Assert.Single(orchestrator.Transcript.Entries, e => e.Kind == EntryKind.Message);
	}

	[Fact]
	public async Task AnAnswerSucceedsWhenTheProjectHasNoOrchestrator() {
		await using var app = await App.Start();
		var project = app.Project("solo");
		var card = app.Card(project, "solo card");
		var decision = app.Ask(project, card, "Answer me anyway?", options: [("yes", null)]);
		Assert.Null(app.Manager.GetProject(project)!.Info.OrchestratorId);
		app.ClearEvents();

		using(var answered = await app.Answer(project, card, decision, """{"choice":0}""")) {
			Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
			Assert.Equal("yes", Assert.Single((await Body(answered))["decisions"]!.AsArray())!["answer"]!.GetValue<string>());
		}
		Assert.Equal("yes", Assert.Single(app.Store.Card(project, card)!.Decisions).Answer);
		// The event still tells every open board; only the wake had nowhere to go.
		Assert.Single(app.DecisionEvents());
		Assert.Empty(await List(app));
	}

	static async Task<JsonNode> Body(HttpResponseMessage response) =>
		JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
}
