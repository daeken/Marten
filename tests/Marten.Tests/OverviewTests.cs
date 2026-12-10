using System.Net;
using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Board;
using Marten.Storage;
using Marten.Tools;
using Marten.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Marten.Tests;

/// <summary>
/// The phase 3a cross-project overview: one bounded, read-only read of board counts across every project, never a
/// card and never a write.
/// </summary>
public class OverviewTests {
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
			app.MapGroup("/api").MapOverview(manager);
			await app.StartAsync();
			var uri = new Uri(app.Urls.Single());
			var pairing = new DevicePairing(home);
			security = new Security(home, new Config { Port = uri.Port, PairingOrigin = "https://paired.example" }) {
				Pairing = pairing, ClientAuth = t => t == "outside" ? t : null,
			};
			var client = new HttpClient { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(15) };
			return new App(dir, app, client, home, security, manager, pairing);
		}

		/// <summary>A project addressed to nobody, the shape a project has before an orchestrator exists.</summary>
		public string Project(string name) {
			var project = Marten.Projects.Project.Create(home.Projects, name, [dir.Path], null, false);
			Manager.LoadAll();
			return project.Info.Id;
		}

		public HttpClient Raw => client;

		public string BoardDir(string projectId) => Path.Combine(home.Projects, projectId, "board");

		public string Card(string projectId, string title, string columnId = "col-backlog",
			params (string Text, string State)[] acceptance) {
			var card = Store.CreateCard(projectId, new CardCreate {
				Title = title, ColumnId = columnId,
				Acceptance = acceptance.Select(a => new AcceptanceItem { Text = a.Text, State = a.State }).ToList(),
			}, "Sera");
			return card.Id;
		}

		public void Ask(string projectId, string cardId, string question, bool blocking = false) =>
			Store.AskDecision(projectId, cardId, new DecisionAsk {
				Question = question, Blocking = blocking, Options = [new DecisionOption { Label = "yes" }],
			}, "Sera");

		public async Task<HttpResponseMessage> Get(string path, string? bearer) {
			using var request = new HttpRequestMessage(HttpMethod.Get, path);
			if(bearer != null) request.Headers.Authorization = new("Bearer", bearer);
			return await client.SendAsync(request);
		}

		public async Task<JsonNode> Overview(string? bearer = null) {
			using var response = await Get("/api/overview", bearer ?? Operator);
			Assert.Equal(HttpStatusCode.OK, response.StatusCode);
			Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
			return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
		}

		public async ValueTask DisposeAsync() {
			client.Dispose();
			await app.StopAsync();
			await app.DisposeAsync();
			dir.Dispose();
		}
	}

	static JsonNode Project(JsonNode overview, string projectId) =>
		overview["projects"]!.AsArray().Single(p => p!["projectId"]!.GetValue<string>() == projectId)!;

	static int Number(JsonNode node, string name) => node[name]!.GetValue<int>();

	static DateTimeOffset Time(JsonNode node, string name) {
		var text = node[name]?.GetValue<string>();
		Assert.False(string.IsNullOrWhiteSpace(text), $"{name} should be a timestamp");
		Assert.True(DateTimeOffset.TryParse(text, out var at));
		return at;
	}

	[Fact]
	public async Task TheOverviewServesBoardCountsInTheDocumentedShape() {
		await using var app = await App.Start();
		var project = app.Project("renderer");
		var bare = app.Project("bare");
		var backlog = app.Card(project, "Ship the renderer", acceptance: [("renders", BoardStates.Met), ("tested", BoardStates.Pending)]);
		var pending = app.Card(project, "Wire input", "col-pending", ("typing works", BoardStates.Pending));
		var archived = app.Card(project, "Old idea", "col-pending", ("retired", BoardStates.Met));
		app.Store.SetArchived(project, archived, true, "Sera");
		app.Ask(project, backlog, "Ship it today?", blocking: true);
		app.Ask(project, pending, "Metal before GL?");
		// A question on an archived card is still open, so it still blocks, exactly as the decision inbox counts it.
		app.Ask(project, archived, "Keep the old idea?", blocking: true);

		var overview = await app.Overview();
		Assert.Equal(2, overview["projects"]!.AsArray().Count);
		Assert.Equal(2, Number(overview, "blockingDecisions"));
		Assert.Equal(0, Number(overview, "agentsWorking"));

		var entry = Project(overview, project);
		Assert.Equal("renderer", entry["name"]!.GetValue<string>());
		Assert.Empty(entry["labels"]!.AsArray());
		Assert.True(entry["hasBoard"]!.GetValue<bool>());
		Assert.Null(entry["unavailable"]);
		Assert.Equal(app.Store.Version(project), Number(entry, "version"));

		// updatedAt is the newest card change and lastActivity is the newest change of any kind; the last decision was
		// both, so they agree here and are real timestamps, not nulls.
		var newest = app.Store.Read(project, includeArchived: true).Cards.Max(c => c.UpdatedAt);
		Assert.Equal(newest, Time(entry, "updatedAt"));
		Assert.Equal(newest, Time(entry, "lastActivity"));

		var columns = entry["columns"]!.AsArray();
		Assert.Equal(["col-backlog", "col-pending", "col-progress", "col-blocked", "col-done"],
			columns.Select(c => c!["id"]!.GetValue<string>()));
		Assert.Equal([0, 1, 2, 3, 4], columns.Select(c => Number(c!, "position")));
		Assert.Equal(["Backlog", "Pending", "In Progress", "Blocked", "Completed"],
			columns.Select(c => c!["title"]!.GetValue<string>()));
		Assert.Equal(1, Number(columns[0]!, "cardCount"));
		Assert.Equal(0, Number(columns[0]!, "archivedCount"));
		Assert.Equal(1, Number(columns[1]!, "cardCount"));
		Assert.Equal(1, Number(columns[1]!, "archivedCount"));

		Assert.Equal(3, Number(entry["cards"]!, "total"));
		Assert.Equal(2, Number(entry["cards"]!, "open"));
		Assert.Equal(1, Number(entry["cards"]!, "archived"));
		// Acceptance is current intent: the archived card's met criterion does not count.
		Assert.Equal(1, Number(entry["acceptance"]!, "met"));
		Assert.Equal(3, Number(entry["acceptance"]!, "total"));
		Assert.Equal(2, Number(entry, "blockingDecisions"));

		// A project without a board says so and carries no counts at all.
		var none = Project(overview, bare);
		Assert.Equal("bare", none["name"]!.GetValue<string>());
		Assert.Empty(none["labels"]!.AsArray());
		Assert.False(none["hasBoard"]!.GetValue<bool>());
		foreach(var absent in new[] { "unavailable", "version", "updatedAt", "columns", "cards", "acceptance", "blockingDecisions", "lastActivity" })
			Assert.Null(none[absent]);
	}

	[Fact]
	public async Task ABoardWithNoCardsHasALastChangeButNoUpdatedAt() {
		await using var app = await App.Start();
		var project = app.Project("fresh");
		app.Store.AddColumn(project, new ColumnCreate { Title = "Ideas" }, "Sera");

		var entry = Project(await app.Overview(), project);
		Assert.True(entry["hasBoard"]!.GetValue<bool>());
		Assert.Equal(1, Number(entry, "version"));
		Assert.Null(entry["updatedAt"]);
		Assert.True(DateTimeOffset.TryParse(entry["lastActivity"]!.GetValue<string>(), out _));
		Assert.Equal(6, entry["columns"]!.AsArray().Count);
		var ideas = entry["columns"]!.AsArray()[5]!;
		Assert.Equal("Ideas", ideas["title"]!.GetValue<string>());
		Assert.Equal(5, Number(ideas, "position"));
		Assert.Equal(0, Number(entry["cards"]!, "total"));
		Assert.Equal(0, Number(entry["acceptance"]!, "total"));
		Assert.Equal(0, Number(entry, "blockingDecisions"));
	}

	[Fact]
	public async Task AnUnreadableBoardIsReportedUnavailableAndNeverFailsThePage() {
		await using var app = await App.Start();
		var good = app.Project("good");
		var broken = app.Project("broken");
		app.Card(good, "fine");
		Directory.CreateDirectory(app.BoardDir(broken));
		var damaged = "{\"cards\": [";
		var path = Path.Combine(app.BoardDir(broken), "board.json");
		File.WriteAllText(path, damaged);

		var overview = await app.Overview();
		var healthy = Project(overview, good);
		Assert.True(healthy["hasBoard"]!.GetValue<bool>());
		Assert.Equal(1, Number(healthy["cards"]!, "total"));

		var unavailable = Project(overview, broken);
		Assert.Equal("broken", unavailable["name"]!.GetValue<string>());
		Assert.True(unavailable["hasBoard"]!.GetValue<bool>());
		Assert.True(unavailable["unavailable"]!.GetValue<bool>());
		foreach(var absent in new[] { "version", "updatedAt", "columns", "cards", "acceptance", "blockingDecisions", "lastActivity" })
			Assert.Null(unavailable[absent]);

		// The damaged board is reported, not repaired or replaced.
		Assert.Equal(damaged, File.ReadAllText(path));
	}

	[Fact]
	public async Task ReadingTheOverviewLeavesEveryBoardByteIdenticalAndEveryVersionUnchanged() {
		await using var app = await App.Start();
		var project = app.Project("quiet");
		var bare = app.Project("bare");
		app.Ask(project, app.Card(project, "quiet card"), "still asked?");
		var board = Path.Combine(app.BoardDir(project), "board.json");
		var history = Path.Combine(app.BoardDir(project), "history.jsonl");
		var boardBefore = File.ReadAllBytes(board);
		var historyBefore = File.ReadAllBytes(history);
		var version = app.Store.Version(project);

		await app.Overview();
		await app.Overview();

		Assert.Equal(boardBefore, File.ReadAllBytes(board));
		Assert.Equal(historyBefore, File.ReadAllBytes(history));
		Assert.Equal(version, app.Store.Version(project));
		// A project with no board does not gain one just by being summarised.
		Assert.False(Directory.Exists(app.BoardDir(bare)));
	}

	[Fact]
	public async Task TheOverviewRefusesAnonymousCallersAndServesPairedOnes() {
		await using var app = await App.Start();
		var project = app.Project("quiet");
		app.Card(project, "quiet card");

		using(var anonymous = await app.Get("/api/overview", null))
			Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
		using(var outside = await app.Get("/api/overview", "outside"))
			Assert.Equal(HttpStatusCode.Forbidden, outside.StatusCode);
		using(var wrong = await app.Get("/api/overview", "not-a-token"))
			Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

		using var request = new HttpRequestMessage(HttpMethod.Get, "/api/overview");
		request.Headers.Authorization = new("Bearer", app.PairedToken);
		request.Headers.Host = "paired.example";
		using var paired = await app.Raw.SendAsync(request);
		Assert.Equal(HttpStatusCode.OK, paired.StatusCode);
		Assert.Equal("no-store", paired.Headers.CacheControl?.ToString());
		var overview = JsonNode.Parse(await paired.Content.ReadAsStringAsync())!;
		Assert.Equal(1, Number(Project(overview, project)["cards"]!, "total"));
	}
}
