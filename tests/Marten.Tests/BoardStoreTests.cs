using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Board;
using Marten.Projects;
using Marten.Storage;
using Marten.Tools;

namespace Marten.Tests;

public class BoardStoreTests {
	sealed class Fixture : IDisposable {
		public TempDir Dir { get; } = new();
		public Home Home { get; }
		public AgentManager Manager { get; }
		public BoardStore Store { get; }
		public string ProjectId { get; }

		public Fixture() {
			Home = new Home(Dir.File("home"));
			Manager = new AgentManager(Home, new Config(), new FakeBackend(), new ToolRegistry());
			ProjectId = Project.Create(Home.Projects, "fixture", [Dir.Path], null, false).Info.Id;
			Manager.LoadAll();
			Store = new BoardStore(() => Manager);
		}

		public string ProjectDir => Path.Combine(Home.Projects, ProjectId);
		public string BoardDir => Path.Combine(ProjectDir, "board");
		public string BoardFile => Path.Combine(BoardDir, "board.json");
		public string HistoryFile => Path.Combine(BoardDir, "history.jsonl");
		public void Dispose() => Dir.Dispose();
	}

	static BoardCard Add(Fixture f, string title, string? column = null) =>
		f.Store.CreateCard(f.ProjectId, new CardCreate { Title = title, ColumnId = column }, "Sera");

	static void WriteBoard(Fixture f, int version, params BoardCard[] cards) {
		Directory.CreateDirectory(f.BoardDir);
		var now = DateTimeOffset.UtcNow;
		JsonIO.Save(f.BoardFile, new BoardSnapshot {
			Version = version,
			Columns = BoardDefaults.Columns.ToList(),
			Cards = cards.Select(c => c with { CreatedAt = now, UpdatedAt = now }).ToList(),
		});
	}

	[Fact]
	public void FreshBoardMaterializesDefaultColumnsWithoutWriting() {
		using var f = new Fixture();
		var board = f.Store.Read(f.ProjectId);
		Assert.Equal(0, board.Version);
		Assert.Equal(["col-backlog", "col-pending", "col-progress", "col-blocked", "col-done"], board.Columns.Select(c => c.Id));
		Assert.Equal(["Backlog", "Pending", "In Progress", "Blocked", "Completed"], board.Columns.Select(c => c.Title));
		Assert.Equal("progress", board.Columns[2].Role);
		Assert.Empty(board.Cards);
		Assert.False(Directory.Exists(f.BoardDir));
		Assert.Equal(0, f.Store.Version(f.ProjectId));
	}

	[Fact]
	public void CreateCardFillsDefaultsAndAppendsHistory() {
		using var f = new Fixture();
		var card = f.Store.CreateCard(f.ProjectId, new CardCreate {
			Title = "  Add XFS support  ",
			Acceptance = [new() { Text = "mkfs.xfs image mounts" }, new() { Text = "fsck passes" }],
			Labels = ["kernel", "", "fs", "kernel"],
			Priority = 2,
		}, "Sera");
		Assert.StartsWith("c-", card.Id);
		Assert.Equal(10, card.Id.Length);
		Assert.Equal("Add XFS support", card.Title);
		Assert.Equal("col-backlog", card.ColumnId);
		Assert.Equal(1024, card.Position);
		Assert.Equal(["ac-1", "ac-2"], card.Acceptance.Select(a => a.Id));
		Assert.All(card.Acceptance, a => Assert.Equal(BoardStates.Pending, a.State));
		Assert.Equal(["kernel", "fs"], card.Labels);
		Assert.Equal(2, card.Priority);
		Assert.Equal("Sera", card.CreatedBy);
		Assert.Equal(1, f.Store.Version(f.ProjectId));

		var saved = JsonNode.Parse(File.ReadAllText(f.BoardFile))!.AsObject();
		Assert.Equal(1, saved["version"]!.GetValue<int>());
		Assert.Equal(5, saved["columns"]!.AsArray().Count);
		Assert.Equal(card.Id, saved["cards"]![0]!["id"]!.GetValue<string>());

		var page = f.Store.History(f.ProjectId, null, 50, null);
		var entry = Assert.Single(page.Entries).Entry;
		Assert.Equal(BoardActions.CardCreate, entry.Action);
		Assert.Equal(card.Id, entry.CardId);
		Assert.Equal("Sera", entry.Actor);
		Assert.Equal(1, entry.Version);
		Assert.Contains("Add XFS support", entry.Summary);
	}

	[Fact]
	public void PatchCardBumpsOncePerAcceptedChangeAndNullClears() {
		using var f = new Fixture();
		var card = Add(f, "one");
		var patched = f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch {
			Title = Optional<string>.Of("renamed"),
			Description = Optional<string>.Of("body"),
			Priority = Optional<int?>.Of(3),
		}, null, null, "Sera");
		Assert.Equal("renamed", patched.Title);
		Assert.Equal("body", patched.Description);
		Assert.Equal(3, patched.Priority);
		Assert.Equal(2, f.Store.Version(f.ProjectId));
		Assert.NotEqual(card.UpdatedAt, patched.UpdatedAt);

		var cleared = f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch {
			Description = Optional<string>.Of(null),
			Priority = Optional<int?>.Of(null),
		}, null, null, "Sera");
		Assert.Null(cleared.Description);
		Assert.Null(cleared.Priority);
		Assert.Equal(3, f.Store.Version(f.ProjectId));

		var unchanged = f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch { Title = Optional<string>.Of("renamed") }, null, null, "Sera");
		Assert.Equal(3, f.Store.Version(f.ProjectId));
		Assert.Equal(cleared.UpdatedAt, unchanged.UpdatedAt);
		Assert.Equal(3, f.Store.History(f.ProjectId, card.Id, 50, null).Entries.Count);
	}

	[Fact]
	public void StaleExpectedVersionAndUpdatedAtAreConflicts() {
		using var f = new Fixture();
		var card = Add(f, "original");
		var conflict = Assert.Throws<BoardVersionConflict>(() =>
			f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch { Title = Optional<string>.Of("lost") }, 0, null, "Sera"));
		Assert.Equal(1, conflict.Version);
		Assert.Equal("original", f.Store.Card(f.ProjectId, card.Id)!.Title);

		var updated = f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch { Title = Optional<string>.Of("seen") }, 1, null, "Sera");
		var stale = Assert.Throws<BoardVersionConflict>(() =>
			f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch { Title = Optional<string>.Of("overwrite") }, null, card.UpdatedAt, "Sera"));
		Assert.Equal(2, stale.Version);

		var accepted = f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch { Title = Optional<string>.Of("next") }, 2, updated.UpdatedAt, "Sera");
		Assert.Equal("next", accepted.Title);
		Assert.Equal(3, f.Store.Version(f.ProjectId));
	}

	[Fact]
	public void PatchCanMoveACardToTheEndOfAnotherColumn() {
		using var f = new Fixture();
		var first = Add(f, "first", "col-pending");
		var moving = Add(f, "moving");
		var patched = f.Store.PatchCard(f.ProjectId, moving.Id, new CardPatch {
			ColumnId = Optional<string>.Of("col-pending"), Title = Optional<string>.Of("moving on"),
		}, null, null, "Sera");
		Assert.Equal("col-pending", patched.ColumnId);
		Assert.Equal("moving on", patched.Title);
		Assert.True(patched.Position > first.Position);
		Assert.Equal(3, f.Store.Version(f.ProjectId));
		var entry = f.Store.History(f.ProjectId, moving.Id, 50, null).Entries[0].Entry;
		Assert.Equal(BoardActions.CardUpdate, entry.Action);
		Assert.Contains("column", entry.Summary);
		Assert.DoesNotContain(f.Store.Read(f.ProjectId).Cards, c => c.ColumnId == "col-backlog");

		var same = f.Store.PatchCard(f.ProjectId, moving.Id, new CardPatch { ColumnId = Optional<string>.Of("col-pending") }, null, null, "Sera");
		Assert.Equal(3, f.Store.Version(f.ProjectId));
		Assert.Equal(patched.Position, same.Position);
		Assert.Throws<BoardReferenceException>(() => f.Store.PatchCard(f.ProjectId, moving.Id,
			new CardPatch { ColumnId = Optional<string>.Of("col-missing") }, null, null, "Sera"));
		Assert.Throws<BoardRequestException>(() => f.Store.PatchCard(f.ProjectId, moving.Id,
			new CardPatch { ColumnId = Optional<string>.Of("  ") }, null, null, "Sera"));
	}

	[Fact]
	public void MoveCardBetweenColumnsKeepsOtherCardsAndSupportsAnchors() {
		using var f = new Fixture();
		var first = Add(f, "first");
		var second = Add(f, "second");
		var moved = f.Store.MoveCard(f.ProjectId, second.Id, "col-progress", null, null, "Sera");
		Assert.Equal("col-progress", moved.ColumnId);
		Assert.Equal(1024, moved.Position);
		Assert.Equal(1024, f.Store.Card(f.ProjectId, first.Id)!.Position);

		var third = Add(f, "third");
		var anchored = f.Store.MoveCard(f.ProjectId, third.Id, new CardMove { ColumnId = "col-progress", Before = second.Id }, null, "Sera");
		Assert.True(anchored.Position < moved.Position);
		var column = f.Store.Read(f.ProjectId).Cards.Where(c => c.ColumnId == "col-progress")
			.OrderBy(c => c.Position).Select(c => c.Title).ToList();
		Assert.Equal(["third", "second"], column);

		var last = f.Store.MoveCard(f.ProjectId, third.Id, new CardMove { ColumnId = "col-progress", After = second.Id }, null, "Sera");
		Assert.True(last.Position > moved.Position);
		Assert.Equal(6, f.Store.Version(f.ProjectId));
		Assert.Equal(3, f.Store.History(f.ProjectId, null, 50, null).Entries.Count(e => e.Entry.Action == BoardActions.CardMove));
	}

	[Fact]
	public void CollidingPositionsRenumberTheColumnInOrder() {
		using var f = new Fixture();
		WriteBoard(f, 5,
			new BoardCard { Id = "c-00000001", ColumnId = "col-backlog", Position = 1024, Title = "A" },
			new BoardCard { Id = "c-00000002", ColumnId = "col-backlog", Position = 1024, Title = "B" },
			new BoardCard { Id = "c-00000003", ColumnId = "col-backlog", Position = 2048, Title = "C" });
		Assert.Equal(5, f.Store.Read(f.ProjectId).Version);

		f.Store.MoveCard(f.ProjectId, "c-00000003", "col-backlog", null, null, "Sera");
		var cards = f.Store.Read(f.ProjectId).Cards.OrderBy(c => c.Position).ToList();
		Assert.Equal(["A", "B", "C"], cards.Select(c => c.Title));
		Assert.Equal([1024, 2048, 3072], cards.Select(c => c.Position));
		Assert.Equal(6, f.Store.Version(f.ProjectId));
	}

	[Fact]
	public void ArchiveHidesCardsWithoutDeletingThem() {
		using var f = new Fixture();
		var card = Add(f, "archivable");
		var archived = f.Store.SetArchived(f.ProjectId, card.Id, true, "Sera");
		Assert.True(archived.Archived);
		Assert.Empty(f.Store.Read(f.ProjectId).Cards);
		Assert.Single(f.Store.Read(f.ProjectId, includeArchived: true).Cards);
		Assert.NotNull(f.Store.Card(f.ProjectId, card.Id));
		Assert.Equal(2, f.Store.Version(f.ProjectId));

		f.Store.SetArchived(f.ProjectId, card.Id, true, "Sera");
		Assert.Equal(2, f.Store.Version(f.ProjectId));

		Assert.False(f.Store.SetArchived(f.ProjectId, card.Id, false, "Sera").Archived);
		Assert.Single(f.Store.Read(f.ProjectId).Cards);
		var actions = f.Store.History(f.ProjectId, card.Id, 50, null).Entries.Select(e => e.Entry.Action).ToList();
		Assert.Contains(BoardActions.CardArchive, actions);
		Assert.Contains(BoardActions.CardRestore, actions);
	}

	[Fact]
	public void ColumnsAreOrderedAndDeletedOnlyWithAHomeForTheirCards() {
		using var f = new Fixture();
		var added = f.Store.AddColumn(f.ProjectId, new ColumnCreate { Title = "Review", Role = "review", Position = 1 }, "Sera");
		Assert.Equal(["col-backlog", added.Columns[1].Id, "col-pending", "col-progress", "col-blocked", "col-done"], added.Columns.Select(c => c.Id));
		Assert.StartsWith("col-", added.Columns[1].Id);
		var reviewId = added.Columns[1].Id;

		var renamed = f.Store.PatchColumn(f.ProjectId, reviewId, new ColumnPatch { Title = Optional<string>.Of("Code review"), Role = Optional<string>.Of(null) }, "Sera");
		Assert.Equal("Code review", renamed.Columns[1].Title);
		Assert.Null(renamed.Columns[1].Role);
		Assert.Equal(2, f.Store.Version(f.ProjectId));

		var moved = f.Store.MoveColumn(f.ProjectId, reviewId, 0, "Sera");
		Assert.Equal(reviewId, moved.Columns[0].Id);
		Assert.Equal(3, f.Store.Version(f.ProjectId));

		var deleted = f.Store.DeleteColumn(f.ProjectId, reviewId, null, "Sera");
		Assert.DoesNotContain(deleted.Columns, c => c.Id == reviewId);
		Assert.Equal(4, f.Store.Version(f.ProjectId));

		var a = Add(f, "a");
		var b = Add(f, "b");
		Assert.Throws<BoardRequestException>(() => f.Store.DeleteColumn(f.ProjectId, "col-backlog", null, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.DeleteColumn(f.ProjectId, "col-backlog", "col-missing", "Sera"));
		var target = f.Store.DeleteColumn(f.ProjectId, "col-backlog", "col-pending", "Sera");
		Assert.DoesNotContain(target.Columns, c => c.Id == "col-backlog");
		var movedCards = target.Cards.Where(c => c.Id == a.Id || c.Id == b.Id).OrderBy(c => c.Position).ToList();
		Assert.Equal([a.Id, b.Id], movedCards.Select(c => c.Id));
		Assert.All(movedCards, c => Assert.Equal("col-pending", c.ColumnId));

		foreach(var id in target.Columns.Skip(1).Select(c => c.Id).ToList())
			target = f.Store.DeleteColumn(f.ProjectId, id, null, "Sera");
		Assert.Single(target.Columns);
		Assert.Throws<BoardRequestException>(() => f.Store.DeleteColumn(f.ProjectId, target.Columns[0].Id, null, "Sera"));
	}

	[Fact]
	public void EvidenceWorkAndDecisionsBumpOnceEach() {
		using var f = new Fixture();
		var card = Add(f, "one");
		var evidence = f.Store.AddEvidence(f.ProjectId, card.Id, new EvidenceAdd { Kind = "commit", Target = "abc1234", Summary = "boots" }, "Sera");
		Assert.Equal("ev-1", Assert.Single(evidence.Evidence).Id);
		Assert.Equal(2, f.Store.Version(f.ProjectId));

		var work = f.Store.AddWork(f.ProjectId, card.Id, new WorkAdd { AgentId = "task-1", Task = "build", Note = "started" }, "Sera");
		Assert.Equal("task-1", Assert.Single(work.Work).AgentId);
		Assert.Equal(3, f.Store.Version(f.ProjectId));

		var asked = f.Store.AskDecision(f.ProjectId, card.Id, new DecisionAsk {
			Question = "Ship it?", Blocking = true,
			Options = [new() { Label = "yes" }, new() { Label = "no", Description = "later" }],
		}, "Sera");
		var decision = Assert.Single(asked.Decisions);
		Assert.Equal("d-1", decision.Id);
		Assert.Equal(BoardStates.Open, decision.State);
		Assert.True(decision.Blocking);
		Assert.Equal(4, f.Store.Version(f.ProjectId));

		var answered = f.Store.AnswerDecision(f.ProjectId, card.Id, "d-1", new DecisionAnswerInput { Choice = 1, Text = "next week" }, "Sera");
		Assert.Equal(BoardStates.Answered, Assert.Single(answered.Decisions).State);
		Assert.Equal("no — next week", Assert.Single(answered.Decisions).Answer);
		Assert.Equal(5, f.Store.Version(f.ProjectId));

		Assert.Throws<BoardRequestException>(() => f.Store.AnswerDecision(f.ProjectId, card.Id, "d-1", new DecisionAnswerInput { Choice = 0 }, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.AnswerDecision(f.ProjectId, card.Id, "d-2", new DecisionAnswerInput { Choice = 0 }, "Sera"));
		var history = f.Store.History(f.ProjectId, card.Id, 50, null).Entries.Select(e => e.Entry.Action).ToList();
		Assert.Equal([BoardActions.DecisionAnswer, BoardActions.DecisionAsk, BoardActions.WorkAttach, BoardActions.EvidenceAdd, BoardActions.CardCreate], history);
	}

	[Fact]
	public void HistoryIsNewestFirstAndPagesBySeq() {
		using var f = new Fixture();
		var a = Add(f, "a");
		Add(f, "b");
		Add(f, "c");
		var first = f.Store.History(f.ProjectId, null, 2, null);
		Assert.Equal(2, first.Entries.Count);
		Assert.True(first.HasOlder);
		Assert.True(first.Entries[0].Seq > first.Entries[1].Seq);
		Assert.Equal(a.Id, f.Store.History(f.ProjectId, a.Id, 50, null).Entries.Single().Entry.CardId);

		var older = f.Store.History(f.ProjectId, null, 2, first.Entries[^1].Seq);
		Assert.Single(older.Entries);
		Assert.False(older.HasOlder);
		Assert.Equal(1, older.Entries[0].Seq);
	}

	[Fact]
	public void DamagedTrailingHistoryLineIsToleratedAndLaterEntriesSurvive() {
		using var f = new Fixture();
		var card = Add(f, "one");
		File.AppendAllText(f.HistoryFile, "{\"at\":\"2026-12");
		Assert.Single(f.Store.History(f.ProjectId, null, 50, null).Entries);

		f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch { Title = Optional<string>.Of("two") }, null, null, "Sera");
		var page = f.Store.History(f.ProjectId, null, 50, null);
		Assert.Equal(2, page.Entries.Count);
		Assert.Equal(BoardActions.CardUpdate, page.Entries[0].Entry.Action);
	}

	[Fact]
	public void UnknownIdsAreDistinguishedFromRequestErrors() {
		using var f = new Fixture();
		var card = Add(f, "one");
		Assert.Throws<BoardNotFoundException>(() => f.Store.Read("no-such-project"));
		Assert.Throws<BoardNotFoundException>(() => f.Store.Version("no-such-project"));
		Assert.Null(f.Store.Card(f.ProjectId, "c-missing"));
		Assert.Throws<BoardNotFoundException>(() => f.Store.PatchCard(f.ProjectId, "c-missing", new CardPatch(), null, null, "Sera"));
		Assert.Throws<BoardNotFoundException>(() => f.Store.SetArchived(f.ProjectId, "c-missing", true, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.CreateCard(f.ProjectId, new CardCreate { Title = "x", ColumnId = "col-missing" }, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.CreateCard(f.ProjectId, new CardCreate { Title = "x", ParentId = "c-missing" }, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.PatchCard(f.ProjectId, card.Id,
			new CardPatch { Dependencies = Optional<List<CardDependency>>.Of([new() { CardId = "c-missing" }]) }, null, null, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.MoveCard(f.ProjectId, card.Id, "col-missing", null, null, "Sera"));
		Assert.Throws<BoardReferenceException>(() => f.Store.AnswerDecision(f.ProjectId, card.Id, "d-missing", new DecisionAnswerInput { Text = "x" }, "Sera"));
		Assert.Throws<BoardRequestException>(() => f.Store.CreateCard(f.ProjectId, new CardCreate { Title = "  " }, "Sera"));
		Assert.Throws<BoardRequestException>(() => f.Store.CreateCard(f.ProjectId, new CardCreate { Title = "x", Acceptance = [new() { Text = " " }] }, "Sera"));
		Assert.Equal(1, f.Store.Version(f.ProjectId));
	}

	[Fact]
	public void BoardDirectoryIsPrivateAndLinksAreRefused() {
		if(OperatingSystem.IsWindows()) return;
		using var f = new Fixture();
		Add(f, "one");
		Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(f.BoardDir));

		var linked = Project.Create(f.Home.Projects, "linked", [f.Dir.Path], null, false);
		var outside = f.Dir.File("outside");
		Directory.CreateDirectory(outside);
		JsonIO.Save(Path.Combine(outside, "board.json"), new BoardSnapshot { Version = 99, Columns = BoardDefaults.Columns.ToList() });
		Directory.CreateSymbolicLink(Path.Combine(linked.Directory, "board"), outside);
		f.Manager.LoadAll();
		Assert.Throws<BoardStorageException>(() => f.Store.Read(linked.Info.Id));
		Assert.Throws<BoardStorageException>(() => f.Store.Version(linked.Info.Id));
		Assert.Throws<BoardStorageException>(() => f.Store.History(linked.Info.Id, null, 50, null));
	}

	[Fact]
	public void PatchReplacesDependenciesAndParentWithValidatedReferences() {
		using var f = new Fixture();
		var parent = Add(f, "parent");
		var child = Add(f, "child");
		var patched = f.Store.PatchCard(f.ProjectId, child.Id, new CardPatch {
			ParentId = Optional<string>.Of(parent.Id),
			Dependencies = Optional<List<CardDependency>>.Of([new() { CardId = parent.Id, Kind = "blocks" }, new() { CardId = parent.Id }]),
			Links = Optional<List<BoardLink>>.Of([new() { Kind = "url", Target = "https://example.test" }]),
			Acceptance = Optional<List<AcceptanceItem>>.Of([new() { Text = "works", State = BoardStates.Met }]),
		}, null, null, "Sera");
		Assert.Equal(parent.Id, patched.ParentId);
		Assert.Single(patched.Dependencies);
		Assert.Equal("blocks", patched.Dependencies[0].Kind);
		Assert.Equal("https://example.test", patched.Links[0].Target);
		Assert.Equal(BoardStates.Met, patched.Acceptance[0].State);
		Assert.Equal(3, f.Store.Version(f.ProjectId));
		Assert.Throws<BoardReferenceException>(() => f.Store.PatchCard(f.ProjectId, child.Id,
			new CardPatch { ParentId = Optional<string>.Of(child.Id) }, null, null, "Sera"));
	}

	[Fact]
	public void DeleteColumnRenumbersTheTargetColumnInsteadOfCollidingAtTheWindowEdge() {
		using var f = new Fixture();
		WriteBoard(f, 5,
			new BoardCard { Id = "c-low", ColumnId = "col-pending", Position = 1024, Title = "low" },
			new BoardCard { Id = "c-top", ColumnId = "col-pending", Position = BoardDefaults.MaxPosition, Title = "top" },
			new BoardCard { Id = "c-x", ColumnId = "col-backlog", Position = 1024, Title = "x" },
			new BoardCard { Id = "c-y", ColumnId = "col-backlog", Position = 2048, Title = "y" });

		var board = f.Store.DeleteColumn(f.ProjectId, "col-backlog", "col-pending", "Sera");
		var rehomed = board.Cards.Where(c => c.ColumnId == "col-pending").OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
		Assert.Equal(["c-low", "c-top", "c-x", "c-y"], rehomed.Select(c => c.Id));
		Assert.Equal(rehomed.Count, rehomed.Select(c => c.Position).Distinct().Count());
		Assert.All(rehomed, c => Assert.InRange(c.Position, 1, BoardDefaults.MaxPosition));
		Assert.Equal([1024, 2048, 3072, 4096], rehomed.Select(c => c.Position));
		Assert.Equal(6, board.Version);
		var all = f.Store.Read(f.ProjectId).Cards.GroupBy(c => c.ColumnId);
		Assert.All(all, column => Assert.Equal(column.Count(), column.Select(c => c.Position).Distinct().Count()));

		// With room to spare the survivors keep their positions and the newcomer lands past them.
		using var g = new Fixture();
		WriteBoard(g, 1,
			new BoardCard { Id = "c-low", ColumnId = "col-pending", Position = 1024, Title = "low" },
			new BoardCard { Id = "c-x", ColumnId = "col-backlog", Position = 1024, Title = "x" });
		var plain = g.Store.DeleteColumn(g.ProjectId, "col-backlog", "col-pending", "Sera");
		Assert.Equal(1024, plain.Cards.Single(c => c.Id == "c-low").Position);
		Assert.Equal(2048, plain.Cards.Single(c => c.Id == "c-x").Position);
	}

	[Fact]
	public void ColumnMutationsHonourAnExpectedVersion() {
		using var f = new Fixture();
		var added = f.Store.AddColumn(f.ProjectId, new ColumnCreate { Title = "Review" }, "Sera");
		var review = added.Columns[^1].Id;
		Assert.Equal(1, added.Version);

		Assert.Throws<BoardVersionConflict>(() => f.Store.PatchColumn(f.ProjectId, review,
			new ColumnPatch { Title = Optional<string>.Of("Code review") }, "Sera", 0));
		Assert.Equal(2, f.Store.PatchColumn(f.ProjectId, review,
			new ColumnPatch { Title = Optional<string>.Of("Code review") }, "Sera", 1).Version);

		Assert.Throws<BoardVersionConflict>(() => f.Store.MoveColumn(f.ProjectId, review, 0, "Sera", 1));
		Assert.Equal(3, f.Store.MoveColumn(f.ProjectId, review, 0, "Sera", 2).Version);

		Assert.Throws<BoardVersionConflict>(() => f.Store.DeleteColumn(f.ProjectId, review, null, "Sera", 2));
		Assert.Equal(4, f.Store.DeleteColumn(f.ProjectId, review, null, "Sera", 3).Version);

		// The conflict carries the version the caller has to re-read.
		var conflict = Assert.Throws<BoardVersionConflict>(() => f.Store.PatchColumn(f.ProjectId, "col-pending",
			new ColumnPatch { Title = Optional<string>.Of("x") }, "Sera", 1));
		Assert.Equal(4, conflict.Version);
	}

	[Fact]
	public void AcceptanceStateIsNormalisedSoACaseSkewedMetStaysMet() {
		using var f = new Fixture();
		var card = f.Store.CreateCard(f.ProjectId, new CardCreate {
			Title = "Boot it",
			Acceptance = [new AcceptanceItem { Text = "mounts", State = " Met " }, new AcceptanceItem { Text = "fsck" }],
		}, "Sera");

		Assert.Equal(BoardStates.Met, card.Acceptance[0].State);
		Assert.Equal(BoardStates.Pending, card.Acceptance[1].State);
		var met = card.Acceptance[0];
		var patched = f.Store.PatchCard(f.ProjectId, card.Id, new CardPatch {
			Acceptance = Optional<List<AcceptanceItem>>.Of([met, card.Acceptance[1] with { State = "MET" }]),
		}, null, null, "Sera");
		Assert.All(patched.Acceptance, item => Assert.Equal(BoardStates.Met, item.State));
		Assert.Equal([met.Id, card.Acceptance[1].Id], patched.Acceptance.Select(item => item.Id));
	}
}
