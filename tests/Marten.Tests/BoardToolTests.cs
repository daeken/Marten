using System.Text.Json;
using Marten.Agents;
using Marten.Board;
using Marten.Storage;
using Marten.Tools;

namespace Marten.Tests;

public class BoardToolTests : IAsyncLifetime {
	readonly TempDir dir = new();
	AgentManager manager;
	Agent alpha, beta, worker, chat;

	public BoardToolTests() {
		manager = NewManager();
		manager.SetPausedAll(true); // Keep model turns from consuming the boards' events.
		alpha = manager.CreateProject("alpha", [dir.Path], null, false).Orchestrator;
		beta = manager.CreateProject("beta", [dir.Path], null, false).Orchestrator;
		worker = manager.SpawnTask(alpha, "worker", false, null, null);
		chat = manager.CreateChat("loose", dir.Path);
	}

	AgentManager NewManager() {
		AgentManager? m = null;
		Func<AgentManager> get = () => m!;
		var tools = new ToolRegistry()
			.Add(new BoardReadTool(get)).Add(new CardCreateTool(get)).Add(new CardUpdateTool(get))
			.Add(new CardMoveTool(get)).Add(new CardArchiveTool(get)).Add(new CardEvidenceTool(get))
			.Add(new CardDecideTool(get));
		return m = new AgentManager(new Home(dir.File("home")), new Config(), new RoutedBackend(), tools) { Boards = new BoardStore(get) };
	}

	public Task InitializeAsync() => Task.CompletedTask;
	public async Task DisposeAsync() {
		await manager.Restart.DrainAsync(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), () => { });
		dir.Dispose();
	}

	Task<ToolOutput> Call(Agent a, string name, object args) =>
		manager.Tools.InvokeAsync(a, name, JsonSerializer.Serialize(args), CancellationToken.None);
	static void Success(ToolOutput output) => Assert.False(output.IsError, output.Text);
	static string CardId(string text) =>
		System.Text.RegularExpressions.Regex.Match(text, @"c-[0-9a-f]{8}").Value;

	string ProjectId(Agent a) => a.Info.ProjectId!;

	[Fact]
	public async Task EveryToolIsListedAndWorksOnTheCallersOwnProject() {
		var names = manager.Tools.SpecsFor(worker).Select(t => t.Name).ToList();
		foreach(var name in new[] { "board_read", "card_create", "card_update", "card_move", "card_archive", "card_evidence", "card_decide" })
			Assert.Contains(name, names);
		// A chat with no project still sees the tools; it gets a refusal when it calls one.
		Assert.Contains("board_read", manager.Tools.SpecsFor(chat).Select(t => t.Name));

		var created = await Call(worker, "card_create", new { title = "Ship the renderer", acceptance = new[] { "tests pass" } });
		Success(created);
		var cardId = CardId(created.Text);
		Assert.StartsWith("c-", cardId);

		var read = await Call(worker, "board_read", new { });
		Success(read);
		Assert.Contains($"Board {ProjectId(worker)}", read.Text);
		Assert.Contains("Backlog, Pending, In Progress, Blocked, Completed", read.Text);
		Assert.Contains(cardId, read.Text);
		Assert.Contains("Backlog", read.Text);
	}

	[Fact]
	public async Task CrossingIntoAnotherProjectIsRefused() {
		Success(await Call(alpha, "card_create", new { title = "alpha card" }));
		var byId = await Call(worker, "board_read", new { project = ProjectId(beta) });
		Assert.True(byId.IsError);
		Assert.Contains("only reach your own project's board", byId.Text);

		var byName = await Call(worker, "board_read", new { project = "beta" });
		Assert.True(byName.IsError);
		Assert.Contains("only reach your own project's board", byName.Text);

		var unknown = await Call(worker, "board_read", new { project = "no-such-project" });
		Assert.True(unknown.IsError);
		Assert.Contains("No project", unknown.Text);

		// Naming your own project (by name) is allowed.
		Success(await Call(worker, "board_read", new { project = "alpha" }));
	}

	[Fact]
	public async Task AChatWithoutAProjectHasNoBoard() {
		foreach(var name in new[] { "board_read", "card_create" }) {
			var refused = await Call(chat, name, new { title = "x" });
			Assert.True(refused.IsError);
			Assert.Contains("no project", refused.Text);
		}
	}

	[Fact]
	public async Task ReadIsBoundedFiltersAndHidesArchived() {
		var store = manager.Boards!;
		var projectId = ProjectId(alpha);
		var backlog = store.Read(projectId).Columns[0].Id;
		for(var i = 1; i <= 55; i++) store.CreateCard(projectId, new CardCreate { Title = $"card {i}" }, "test");
		var blocked = store.Read(projectId).Columns[3].Id;
		foreach(var label in new[] { "kernel", "fs" })
			store.CreateCard(projectId, new CardCreate { Title = $"kernel work {label}", ColumnId = blocked, Labels = [label] }, "test");
		var special = store.Read(projectId).Cards.Last(c => c.Title == "card 1");
		store.SetArchived(projectId, special.Id, true, "test");

		var @default = await Call(worker, "board_read", new { });
		Success(@default);
		Assert.Contains("56 cards, archived hidden; listing 50.", @default.Text);
		Assert.Contains("…and 6 more", @default.Text);
		Assert.DoesNotContain(special.Id, @default.Text);

		var two = await Call(worker, "board_read", new { limit = 2 });
		Success(two);
		Assert.Contains("listing 2.", two.Text);
		Assert.Contains("…and 54 more", two.Text);

		var capped = await Call(worker, "board_read", new { limit = 999 });
		Success(capped);
		Assert.Contains("limit capped at 200.", capped.Text);
		Assert.Contains("listing 56.", capped.Text);

		var inBlocked = await Call(worker, "board_read", new { column = "Blocked" });
		Success(inBlocked);
		Assert.Contains("2 cards", inBlocked.Text);
		Assert.Contains("kernel work kernel", inBlocked.Text);
		Assert.DoesNotContain("card 7", inBlocked.Text);

		var kernel = await Call(worker, "board_read", new { label = "kernel" });
		Success(kernel);
		Assert.Contains("1 card", kernel.Text);
		Assert.Contains("kernel work kernel", kernel.Text);

		var archived = await Call(worker, "board_read", new { includeArchived = true });
		Success(archived);
		Assert.Contains("57 cards, including archived", archived.Text);
		Assert.Contains(special.Id, archived.Text);

		var badColumn = await Call(worker, "board_read", new { column = "Nowhere" });
		Assert.True(badColumn.IsError);
		Assert.Contains("Backlog", badColumn.Text);
		Assert.Equal(56, store.Read(projectId).Cards.Count);
		Assert.Equal(backlog, store.Read(projectId).Columns[0].Id);
	}

	[Fact]
	public async Task CreateUpdateMoveEvidenceDecideAndArchiveRoundTrip() {
		var created = await Call(worker, "card_create", new {
			title = "Ship the renderer", column = "Pending", description = "Needs a plan.",
			acceptance = new[] { "tests pass", "no regressions" },
		});
		Success(created);
		var cardId = CardId(created.Text);

		var afterCreate = await Call(worker, "board_read", new { cardId });
		Success(afterCreate);
		Assert.Contains("column: Pending", afterCreate.Text);
		Assert.Contains("0/2 met", afterCreate.Text);
		Assert.Contains("pending ", afterCreate.Text);
		Assert.Contains("tests pass", afterCreate.Text);
		Assert.Contains("description: Needs a plan.", afterCreate.Text);

		var updated = await Call(worker, "card_update", new {
			cardId, title = "Ship the renderer v2", priority = 3, labels = new[] { "renderer", "release" },
			progress = "AArch64 boots; userspace outstanding.", acceptance = new[] { "one", "two", "three" },
		});
		Success(updated);
		Assert.Contains("title", updated.Text);
		Assert.Contains("priority 3", updated.Text);

		var moved = await Call(worker, "card_move", new { cardId, column = "In Progress" });
		Success(moved);
		Assert.Contains("In Progress", moved.Text);

		var evidence = await Call(worker, "card_evidence", new { cardId, kind = "commit", target = "abc1234", summary = "renderer builds" });
		Success(evidence);
		var decision = await Call(worker, "card_decide", new {
			cardId, question = "Which renderer?", options = new[] { "native", "port" }, recommendation = "native", blocking = true,
		});
		Success(decision);

		var detail = await Call(worker, "board_read", new { cardId });
		Success(detail);
		Assert.Contains("Ship the renderer v2", detail.Text);
		Assert.Contains("column: In Progress", detail.Text);
		Assert.Contains("priority 3", detail.Text);
		Assert.Contains("labels: renderer, release", detail.Text);
		Assert.Contains("0/3 met", detail.Text);
		Assert.Contains("progress: AArch64 boots; userspace outstanding.", detail.Text);
		Assert.Contains("commit abc1234: renderer builds", detail.Text);
		Assert.Contains("blocking open: Which renderer?", detail.Text);
		Assert.Contains("options: native / port", detail.Text);
		Assert.Contains("recommended: native", detail.Text);
		Assert.Contains("blocking decision", (await Call(worker, "board_read", new { })).Text);

		var archived = await Call(worker, "card_archive", new { cardId });
		Success(archived);
		Assert.Contains("Archived", archived.Text);
		Assert.DoesNotContain(cardId, (await Call(worker, "board_read", new { })).Text);
		Assert.Contains(cardId, (await Call(worker, "board_read", new { includeArchived = true })).Text);
		Assert.Contains("archived", (await Call(worker, "board_read", new { cardId })).Text);

		var restored = await Call(worker, "card_archive", new { cardId, archived = false });
		Success(restored);
		Assert.Contains("Restored", restored.Text);
		Assert.Contains(cardId, (await Call(worker, "board_read", new { })).Text);
	}

	[Fact]
	public async Task AnUpdateCanChangeFieldsAndTheColumnAtOnce() {
		var created = await Call(worker, "card_create", new { title = "Two changes" });
		Success(created);
		var cardId = CardId(created.Text);

		var version = manager.Boards!.Version(ProjectId(worker));
		var updated = await Call(worker, "card_update", new { cardId, column = "Completed", progress = "done", labels = new[] { "one" } });
		Success(updated);
		Assert.Contains("column: Completed", updated.Text);
		Assert.Equal(version + 1, manager.Boards!.Version(ProjectId(worker)));

		var detail = await Call(worker, "board_read", new { cardId });
		Success(detail);
		Assert.Contains("column: Completed", detail.Text);
		Assert.Contains("progress: done", detail.Text);
		Assert.Contains("labels: one", detail.Text);
	}

	[Fact]
	public async Task AnUpdateNeedsAFieldAndAnUnknownCardIsAnError() {
		var nothing = await Call(worker, "card_update", new { cardId = "c-00000000" });
		Assert.True(nothing.IsError);
		Assert.Contains("at least one field", nothing.Text);

		var title = await Call(worker, "card_update", new { cardId = "c-00000000", title = "x" });
		Assert.True(title.IsError);
		Assert.Contains("No card c-00000000", title.Text);

		var move = await Call(worker, "card_move", new { cardId = "c-00000000", column = "Pending" });
		Assert.True(move.IsError);
		Assert.Contains("No card c-00000000", move.Text);

		var badColumn = await Call(alpha, "card_create", new { title = "x", column = "Nowhere" });
		Assert.True(badColumn.IsError);
		Assert.Contains("No column Nowhere", badColumn.Text);

		var fewOptions = await Call(worker, "card_decide", new { cardId = "c-00000000", question = "q", options = new[] { "only" } });
		Assert.True(fewOptions.IsError);
		Assert.Contains("2 to 6 options", fewOptions.Text);
	}

	[Fact]
	public async Task AStaleVersionIsReportedWithTheCurrentOneInsteadOfRetrying() {
		var store = manager.Boards!;
		var projectId = ProjectId(alpha);
		var card = store.CreateCard(projectId, new CardCreate { Title = "original" }, "test");
		var read = store.Card(projectId, card.Id)!;
		var version = store.Version(projectId);
		store.PatchCard(projectId, card.Id, new CardPatch { Title = Optional<string>.Of("edited by Sera") }, null, read.UpdatedAt, "Sera");

		var conflict = Assert.Throws<ToolException>(() =>
			new BoardAccess(manager).Patch(projectId, card.Id, "agent echo", null, null, null, null, null, null, null, read.UpdatedAt, worker));
		Assert.Contains("Not changed", conflict.Message);
		Assert.Contains($"v{version + 1}", conflict.Message);
		Assert.Contains($"board_read cardId={card.Id}", conflict.Message);
		Assert.Equal("edited by Sera", store.Card(projectId, card.Id)!.Title);

		var moveConflict = Assert.Throws<ToolException>(() =>
			new BoardAccess(manager).Move(projectId, card.Id, store.Read(projectId).Columns[1].Id, null, version, worker));
		Assert.Contains("Not changed", moveConflict.Message);
		Assert.Contains("board_read cardId=", moveConflict.Message);
		Assert.Equal(store.Read(projectId).Columns[0].Id, store.Card(projectId, card.Id)!.ColumnId);
	}
}
