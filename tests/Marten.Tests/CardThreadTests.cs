using Marten.Agents;
using Marten.Board;
using Marten.Projects;
using Marten.Storage;
using Marten.Tools;

namespace Marten.Tests;

public class CardThreadTests {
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

		public string BoardDir => Path.Combine(Home.Projects, ProjectId, "board");
		public string CardDir(string cardId) => Path.Combine(BoardDir, "cards", cardId);
		public string ThreadFile(string cardId) => Path.Combine(CardDir(cardId), "conversation.jsonl");
		public void Dispose() => Dir.Dispose();
	}

	static BoardCard Add(Fixture f, string title = "one") =>
		f.Store.CreateCard(f.ProjectId, new CardCreate { Title = title }, "Sera");

	[Fact]
	public void AppendedMessagesReadBackInOrderAndPageByCursor() {
		using var f = new Fixture();
		var card = Add(f);
		var version = f.Store.Version(f.ProjectId);

		var first = f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "  Can you land this?  ");
		Assert.Equal(1, first.Seq);
		Assert.Equal("Can you land this?", first.Text);
		Assert.Equal(ThreadRoles.Sera, first.Role);
		Assert.Equal("Sera", first.Author);
		var second = f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Agent, "Orchestrator (orch-1)", "On it.");
		Assert.Equal(2, second.Seq);

		var all = f.Store.Messages(f.ProjectId, card.Id);
		Assert.Equal(["Can you land this?", "On it."], all.Messages.Select(m => m.Text));
		Assert.Equal([1, 2], all.Messages.Select(m => m.Seq));
		Assert.Equal(2, all.LastSeq);
		Assert.False(all.HasOlder);
		// Chat is not board state: the version does not move.
		Assert.Equal(version, f.Store.Version(f.ProjectId));

		var tail = f.Store.Messages(f.ProjectId, card.Id, first.Seq);
		Assert.Equal("On it.", Assert.Single(tail.Messages).Text);
		Assert.True(tail.HasOlder);

		// A cursor past the end returns nothing and still reports the newest seq, so it never runs backwards.
		var ahead = f.Store.Messages(f.ProjectId, card.Id, 99);
		Assert.Empty(ahead.Messages);
		Assert.Equal(2, ahead.LastSeq);
	}

	[Fact]
	public void ALimitReturnsTheNewestMessagesAndBeforePagesBackwards() {
		using var f = new Fixture();
		var card = Add(f);
		for(var i = 1; i <= 7; i++) f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", $"m{i}");

		var page = f.Store.Messages(f.ProjectId, card.Id, null, 2);
		Assert.Equal(["m6", "m7"], page.Messages.Select(m => m.Text));
		Assert.True(page.HasOlder);
		Assert.Equal(7, page.LastSeq);

		// before ends the page immediately before a seq: newest-first selection, chronological answer.
		var older = f.Store.Messages(f.ProjectId, card.Id, null, 2, before: 6);
		Assert.Equal(["m4", "m5"], older.Messages.Select(m => m.Text));
		Assert.True(older.HasOlder);
		Assert.Equal(7, older.LastSeq);

		var oldest = f.Store.Messages(f.ProjectId, card.Id, null, 2, before: older.Messages[0].Seq);
		Assert.Equal(["m2", "m3"], oldest.Messages.Select(m => m.Text));
		Assert.True(oldest.HasOlder);

		var start = f.Store.Messages(f.ProjectId, card.Id, null, 2, before: 2);
		Assert.Equal("m1", Assert.Single(start.Messages).Text);
		Assert.False(start.HasOlder);

		// Both cursors together bound the window.
		var bounded = f.Store.Messages(f.ProjectId, card.Id, 2, 10, before: 5);
		Assert.Equal(["m3", "m4"], bounded.Messages.Select(m => m.Text));

		// The cap is a clamp, not an error.
		Assert.Equal(7, f.Store.Messages(f.ProjectId, card.Id, null, 10_000).Messages.Count);
		Assert.Equal("m7", Assert.Single(f.Store.Messages(f.ProjectId, card.Id, 6, 0).Messages).Text);
	}

	[Fact]
	public void ADamagedTrailingLineIsToleratedAndTheNextMessageSurvivesIt() {
		using var f = new Fixture();
		var card = Add(f);
		f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "kept");
		File.AppendAllText(f.ThreadFile(card.Id), "{\"seq\":2,\"text\":\"trunc");

		var page = f.Store.Messages(f.ProjectId, card.Id);
		Assert.Equal("kept", Assert.Single(page.Messages).Text);
		Assert.Equal(1, page.LastSeq);

		var next = f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "after the damage");
		Assert.Equal(3, next.Seq); // the partial line keeps its seq; the append terminates it
		Assert.Equal(["kept", "after the damage"], f.Store.Messages(f.ProjectId, card.Id).Messages.Select(m => m.Text));
	}

	[Fact]
	public void EmptyOversizedAndUnknownAreRefused() {
		using var f = new Fixture();
		var card = Add(f);
		Assert.Throws<BoardRequestException>(() => f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "   "));
		Assert.Throws<BoardRequestException>(() => f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", null));

		var refused = Assert.Throws<BoardRequestException>(() =>
			f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", new string('x', BoardStore.ThreadTextMax + 1)));
		Assert.Contains("8,192", refused.Message);
		// The cap counts UTF-8 bytes, so 5,000 two-byte characters are over the line even though they are under 8,192 characters.
		var wide = Assert.Throws<BoardRequestException>(() =>
			f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", new string('\u00e9', 5_000)));
		Assert.Contains("10,000", wide.Message);
		Assert.Equal(BoardStore.ThreadTextMax, f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", new string('y', BoardStore.ThreadTextMax)).Text.Length);
		Assert.Single(f.Store.Messages(f.ProjectId, card.Id).Messages);

		Assert.Throws<BoardNotFoundException>(() => f.Store.Append(f.ProjectId, "c-missing", ThreadRoles.Sera, "Sera", "x"));
		Assert.Throws<BoardNotFoundException>(() => f.Store.Messages(f.ProjectId, "c-missing"));
		Assert.Throws<BoardNotFoundException>(() => f.Store.Messages("no-such-project", card.Id));
	}

	[Fact]
	public void AnArchivedCardKeepsItsThread() {
		using var f = new Fixture();
		var card = Add(f);
		f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "before archiving");
		f.Store.SetArchived(f.ProjectId, card.Id, true, "Sera");

		Assert.Equal("before archiving", Assert.Single(f.Store.Messages(f.ProjectId, card.Id).Messages).Text);
		Assert.Equal(2, f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Agent, "Orchestrator (orch-1)", "still here").Seq);
	}

	[Fact]
	public void CardDirectoriesArePrivateReadsWriteNothingAndLinksAreRefused() {
		if(OperatingSystem.IsWindows()) return;
		using var f = new Fixture();
		var card = Add(f);

		Assert.Empty(f.Store.Messages(f.ProjectId, card.Id).Messages);
		Assert.False(Directory.Exists(Path.Combine(f.BoardDir, "cards"))); // reading a conversation writes nothing

		f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "hello");
		var privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
		Assert.Equal(privateMode, File.GetUnixFileMode(Path.Combine(f.BoardDir, "cards")));
		Assert.Equal(privateMode, File.GetUnixFileMode(f.CardDir(card.Id)));

		// A thread replaced by a link is refused rather than followed, and so is a linked board directory.
		var outside = f.Dir.File("outside.jsonl");
		File.WriteAllText(outside, "{\"seq\":1,\"text\":\"outside\"}\n");
		File.Delete(f.ThreadFile(card.Id));
		File.CreateSymbolicLink(f.ThreadFile(card.Id), outside);
		Assert.Throws<BoardStorageException>(() => f.Store.Messages(f.ProjectId, card.Id));
		Assert.Throws<BoardStorageException>(() => f.Store.Append(f.ProjectId, card.Id, ThreadRoles.Sera, "Sera", "x"));

		var linked = Project.Create(f.Home.Projects, "linked", [f.Dir.Path], null, false);
		var elsewhere = f.Dir.File("elsewhere");
		Directory.CreateDirectory(elsewhere);
		Directory.CreateSymbolicLink(Path.Combine(linked.Directory, "board"), elsewhere);
		f.Manager.LoadAll();
		Assert.Throws<BoardStorageException>(() => f.Store.Messages(linked.Info.Id, card.Id));
		Assert.Throws<BoardStorageException>(() => f.Store.Append(linked.Info.Id, card.Id, ThreadRoles.Sera, "Sera", "x"));
	}
}
