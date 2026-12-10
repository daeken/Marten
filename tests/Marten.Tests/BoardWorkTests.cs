using System.Text.Json;
using Marten.Agents;
using Marten.Board;
using Marten.Storage;
using Marten.Tools;

namespace Marten.Tests;

/// <summary>Phase 2b: card_work, and the evidence a passing completion check records by itself.</summary>
public class BoardWorkTests : IAsyncLifetime {
	readonly TempDir dir = new();
	AgentManager manager;
	Agent alpha, beta, worker, chat;

	public BoardWorkTests() {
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
			.Add(new BoardReadTool(get)).Add(new CardCreateTool(get)).Add(new CardWorkTool(get))
			.Add(new CardEvidenceTool(get))
			.Add(new TaskAddTool(get)).Add(new TaskUpdateTool(get));
		m = new AgentManager(new Home(dir.File("home")), new Config(), new RoutedBackend(), tools) { Boards = new BoardStore(get) };
		return m;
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
	BoardStore Store => manager.Boards!;

	[Fact]
	public async Task AttachIsNormalizedHeldOnceAndDetachedByIdentity() {
		var cardId = CardId((await Call(worker, "card_create", new { title = "Renderer" })).Text);
		var projectId = ProjectId(worker);
		var version = Store.Version(projectId);

		var attached = await Call(worker, "card_work", new { cardId, kind = "commit", target = "  abc1234  ", title = "renderer builds" });
		Success(attached);
		Assert.Contains("1 work item", attached.Text);
		var item = Assert.Single(Store.Card(projectId, cardId)!.Work);
		Assert.Equal(BoardWorkKinds.Commit, item.Kind);
		Assert.Equal("abc1234", item.Target);
		Assert.Equal("renderer builds", item.Title);
		Assert.Equal(worker.Info.Id, item.AgentId);
		Assert.Equal(version + 1, Store.Version(projectId));

		// The same kind and target is the same association: success, one item, no new version.
		var again = await Call(worker, "card_work", new { cardId, kind = "commit", target = "abc1234" });
		Success(again);
		Assert.Contains("already lists commit abc1234", again.Text);
		Assert.Single(Store.Card(projectId, cardId)!.Work);
		Assert.Equal(version + 1, Store.Version(projectId));

		var detail = await Call(worker, "board_read", new { cardId });
		Success(detail);
		Assert.Contains("commit abc1234 — renderer builds", detail.Text);

		var detached = await Call(worker, "card_work", new { cardId, kind = "commit", target = "abc1234", detach = true });
		Success(detached);
		Assert.Contains("Detached commit abc1234", detached.Text);
		Assert.Empty(Store.Card(projectId, cardId)!.Work);
		Assert.Equal(version + 2, Store.Version(projectId));

		// Detaching what is not there is a no-op that still succeeds.
		var missing = await Call(worker, "card_work", new { cardId, kind = "commit", target = "abc1234", detach = true });
		Success(missing);
		Assert.Contains("has no commit abc1234 work item", missing.Text);
		Assert.Equal(version + 2, Store.Version(projectId));
	}

	[Fact]
	public async Task EveryKindAttachesAndOnlyTheMatchingItemDetaches() {
		var cardId = CardId((await Call(worker, "card_create", new { title = "All kinds" })).Text);
		var projectId = ProjectId(worker);
		var task = worker.AddTask("renderer tests", alpha.Info.Id, "echo ok");

		Success(await Call(worker, "card_work", new { cardId, kind = "task", target = $"#{task.Id}" }));
		Success(await Call(worker, "card_work", new { cardId, kind = "session", target = "s-9" }));
		Success(await Call(worker, "card_work", new { cardId, kind = "agent", target = alpha.Info.Id }));
		Success(await Call(worker, "card_work", new { cardId, kind = "commit", target = "abc1234" }));
		Success(await Call(worker, "card_work", new { cardId, kind = "pr", target = "#42" }));
		Success(await Call(worker, "card_work", new { cardId, kind = "url", target = "https://example.com/design" }));
		var work = Store.Card(projectId, cardId)!.Work;
		Assert.Equal(6, work.Count);
		Assert.Equal(BoardWorkKinds.All.Order(), work.Select(w => w.Kind).Order());
		// A task item names the caller's own task, and a leading # on a number is not part of it.
		var named = work.Single(w => w.Kind == BoardWorkKinds.Task);
		Assert.Equal(task.Id.ToString(), named.Target);
		Assert.Equal(task.Id.ToString(), named.Task);
		Assert.Equal(worker.Info.Id, named.AgentId);
		Assert.Equal("42", work.Single(w => w.Kind == BoardWorkKinds.Pr).Target);
		// A work item naming an agent is that agent's work.
		Assert.Equal(alpha.Info.Id, work.Single(w => w.Kind == BoardWorkKinds.Agent).AgentId);

		Success(await Call(worker, "card_work", new { cardId, kind = "session", target = "s-9", detach = true }));
		var after = Store.Card(projectId, cardId)!.Work;
		Assert.Equal(5, after.Count);
		Assert.DoesNotContain(after, w => w.Kind == BoardWorkKinds.Session);
		Assert.Contains(after, w => w.Kind == BoardWorkKinds.Task && w.Target == task.Id.ToString());
		// Detaching a work item never changes the task.
		Assert.Equal(TaskState.Open, worker.GetTask(task.Id)!.State);
	}

	[Fact]
	public async Task RefusalsNameTheProblemAndChangeNothing() {
		var cardId = CardId((await Call(worker, "card_create", new { title = "Refusals" })).Text);
		var projectId = ProjectId(worker);
		var version = Store.Version(projectId);

		var unknownKind = await Call(worker, "card_work", new { cardId, kind = "banana", target = "x" });
		Assert.True(unknownKind.IsError);
		Assert.Contains("Unknown work kind", unknownKind.Text);
		Assert.Contains("task, session, agent, commit, pr, url", unknownKind.Text);

		var blank = await Call(worker, "card_work", new { cardId, kind = "commit", target = "   " });
		Assert.True(blank.IsError);
		Assert.Contains("needs a target", blank.Text);

		var selfById = await Call(worker, "card_work", new { cardId, kind = "agent", target = worker.Info.Id });
		Assert.True(selfById.IsError);
		Assert.Contains("can't attach", selfById.Text);
		var selfByName = await Call(worker, "card_work", new { cardId, kind = "agent", target = worker.Info.Name, detach = true });
		Assert.True(selfByName.IsError);
		Assert.Contains("can't attach", selfByName.Text);

		var noCard = await Call(worker, "card_work", new { cardId = "c-00000000", kind = "commit", target = "abc1234" });
		Assert.True(noCard.IsError);
		Assert.Contains("Unknown card c-00000000", noCard.Text);

		var noProject = await Call(chat, "card_work", new { cardId, kind = "commit", target = "abc1234" });
		Assert.True(noProject.IsError);
		Assert.Contains("no project", noProject.Text);

		var crossed = await Call(worker, "card_work", new { cardId, kind = "commit", target = "abc1234", project = ProjectId(beta) });
		Assert.True(crossed.IsError);
		Assert.Contains("only reach your own project's board", crossed.Text);

		Assert.Empty(Store.Card(projectId, cardId)!.Work);
		Assert.Equal(version, Store.Version(projectId));
		Assert.Empty(Store.Read(ProjectId(beta)).Cards);
	}

	[Fact]
	public async Task APassingCheckRecordsEvidenceOnceOnEveryCardThatNamesTheTask() {
		const string check = "echo ok";
		var projectId = ProjectId(worker);
		var named = Store.CreateCard(projectId, new CardCreate { Title = "Named", Acceptance = [new() { Text = "passes" }] }, "test");
		var other = Store.CreateCard(projectId, new CardCreate { Title = "Other" }, "test");
		var task = worker.AddTask("Write the renderer", alpha.Info.Id, check);
		Success(await Call(worker, "card_work", new { cardId = named.Id, kind = "task", target = task.Id.ToString() }));
		Success(await Call(worker, "card_work", new { cardId = other.Id, kind = "task", target = "999" }));
		var version = Store.Version(projectId);

		var done = await Call(worker, "task_update", new { id = task.Id, state = "done", reason = "ship it" });
		Success(done);
		Assert.Equal(TaskState.Done, worker.GetTask(task.Id)!.State);

		var card = Store.Card(projectId, named.Id)!;
		var evidence = Assert.Single(card.Evidence);
		Assert.Equal(TaskEvidence.Kind, evidence.Kind);
		Assert.Equal(check, evidence.Target);
		Assert.Contains(worker.Info.Id, evidence.Summary);
		Assert.Contains(worker.Info.Name, evidence.Summary);
		Assert.Contains($"#{task.Id}", evidence.Summary);
		Assert.Contains("passed", evidence.Summary);
		Assert.Equal($"{worker.Info.Name} ({worker.Info.Id})", evidence.By);
		Assert.True(evidence.Automatic);
		Assert.Contains("automatic test", (await Call(worker, "board_read", new { cardId = named.Id })).Text);
		// Mechanical evidence moves nothing else on the card.
		Assert.Equal(BoardStates.Pending, Assert.Single(card.Acceptance).State);
		Assert.Equal(named.ColumnId, card.ColumnId);
		Assert.Empty(Store.Card(projectId, other.Id)!.Evidence);
		// One card, one append, one version.
		Assert.Equal(version + 1, Store.Version(projectId));

		// The same completion again is the same fact: no second item and no new version.
		Success(await Call(worker, "task_update", new { id = task.Id, state = "open" }));
		var reopenedVersion = Store.Version(projectId);
		Success(await Call(worker, "task_update", new { id = task.Id, state = "done", reason = "again" }));
		Assert.Single(Store.Card(projectId, named.Id)!.Evidence);
		Assert.Equal(reopenedVersion, Store.Version(projectId));
	}

	[Fact]
	public async Task WorkLinesShowTheLiveStatusOfTheAgentTheyName() {
		var cardId = CardId((await Call(worker, "card_create", new { title = "Live status" })).Text);
		var projectId = ProjectId(worker);
		worker.AddTask("Build the renderer", alpha.Info.Id);
		worker.SetCommandSlotWait("dotnet build");
		Success(await Call(worker, "card_work", new { cardId, kind = "commit", target = "abc1234" }));
		Success(await Call(worker, "card_work", new { cardId, kind = "agent", target = alpha.Info.Id }));

		var detail = await Call(worker, "board_read", new { cardId });
		Success(detail);
		// The item is the worker's own work: its status, its status line and the task it is on, all bounded.
		Assert.Contains($"commit abc1234 (by {worker.Info.Id}) [waiting for a slot — Build the renderer (Command slot: dotnet build)]", detail.Text);
		// An agent with no task of its own shows its status and nothing else.
		Assert.Contains($"agent {alpha.Info.Id} [idle]", detail.Text);
		// Served, never stored.
		Assert.All(Store.Card(projectId, cardId)!.Work, item => Assert.Null(item.AgentStatus));
		worker.SetCommandSlotWait(null);
	}

	[Fact]
	public async Task HandAddedEvidenceIsNeverMarkedAutomatic() {
		var projectId = ProjectId(worker);
		var cardId = CardId((await Call(worker, "card_create", new { title = "Hand added" })).Text);
		Success(await Call(worker, "card_evidence", new { cardId, kind = "test", target = "dotnet test", summary = "ran it" }));
		var evidence = Assert.Single(Store.Card(projectId, cardId)!.Evidence);
		Assert.False(evidence.Automatic);
		Assert.DoesNotContain("automatic", (await Call(worker, "board_read", new { cardId })).Text);
	}

	[Fact]
	public async Task ATaskNobodyNamesWritesNoEvidence() {
		var projectId = ProjectId(worker);
		var card = Store.CreateCard(projectId, new CardCreate { Title = "Unrelated" }, "test");
		var version = Store.Version(projectId);
		var task = worker.AddTask("Nobody's card", alpha.Info.Id, "exit 0");

		Success(await Call(worker, "task_update", new { id = task.Id, state = "done", reason = "done" }));
		Assert.Equal(TaskState.Done, worker.GetTask(task.Id)!.State);
		Assert.Empty(Store.Card(projectId, card.Id)!.Evidence);
		Assert.Equal(version, Store.Version(projectId));
	}

	[Fact]
	public async Task ATaskWithoutACheckWritesNoEvidence() {
		var projectId = ProjectId(worker);
		var card = Store.CreateCard(projectId, new CardCreate { Title = "No check" }, "test");
		var task = worker.AddTask("No check either", alpha.Info.Id);
		Success(await Call(worker, "card_work", new { cardId = card.Id, kind = "task", target = task.Id.ToString() }));
		var version = Store.Version(projectId);

		Success(await Call(worker, "task_update", new { id = task.Id, state = "done", reason = "done" }));
		Assert.Empty(Store.Card(projectId, card.Id)!.Evidence);
		Assert.Equal(version, Store.Version(projectId));
	}

	[Fact]
	public async Task ADamagedBoardNeverFailsACompletion() {
		var projectId = ProjectId(worker);
		var card = Store.CreateCard(projectId, new CardCreate { Title = "Board goes bad" }, "test");
		var task = worker.AddTask("Still finishes", alpha.Info.Id, "exit 0");
		Success(await Call(worker, "card_work", new { cardId = card.Id, kind = "task", target = task.Id.ToString() }));

		var boardFile = Path.Combine(manager.GetProject(projectId)!.Directory, "board", "board.json");
		File.WriteAllText(boardFile, "{ not json");
		var done = await Call(worker, "task_update", new { id = task.Id, state = "done", reason = "board is broken" });
		Assert.False(done.IsError, done.Text);
		Assert.Equal(TaskState.Done, worker.GetTask(task.Id)!.State);
		Assert.True(worker.GetTask(task.Id)!.LastCheck!.Passed);
	}

	[Fact]
	public async Task OneCompletionWritesToAtMostAHandfulOfCards() {
		var projectId = ProjectId(worker);
		var task = worker.AddTask("Named by many", alpha.Info.Id, "exit 0");
		var cards = new List<BoardCard>();
		for(var i = 0; i < TaskEvidence.MaxCards + 2; i++) {
			var card = Store.CreateCard(projectId, new CardCreate { Title = $"names it {i}" }, "test");
			Success(await Call(worker, "card_work", new { cardId = card.Id, kind = "task", target = task.Id.ToString() }));
			cards.Add(card);
		}

		Success(await Call(worker, "task_update", new { id = task.Id, state = "done", reason = "all named" }));
		Assert.Equal(TaskEvidence.MaxCards, cards.Count(c => Store.Card(projectId, c.Id)!.Evidence.Count == 1));
	}
}
