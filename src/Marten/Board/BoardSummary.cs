using System.Text;
using System.Text.Json;
using Marten.Projects;
using Marten.Storage;

namespace Marten.Board;

/// <summary>
/// One board reduced to the counts the cross-project overview (docs/kanban.md phase 3a) serves: column sizes, card
/// totals, acceptance progress, open blocking decisions and when the board last moved. It carries no card, so a page
/// needs no per-project follow-up and nothing about a card leaks past its counts.
/// </summary>
public sealed record BoardSummary {
	public int Version { get; init; }
	/// <summary>When a card on the board last changed, archived cards included; null when the board has no cards.</summary>
	public DateTimeOffset? UpdatedAt { get; init; }
	public List<ColumnSummary> Columns { get; init; } = [];
	public CardTotals Cards { get; init; } = new(0, 0, 0);
	/// <summary>Acceptance progress over the cards that are not archived: archived work is history, not current intent.</summary>
	public AcceptanceTotals Acceptance { get; init; } = new(0, 0);
	/// <summary>Open decisions marked blocking, on every card: archiving a card does not answer its question, as in the inbox.</summary>
	public int BlockingDecisions { get; init; }
	/// <summary>When anything on the board last moved, column edits included; never earlier than <see cref="UpdatedAt"/>.</summary>
	public DateTimeOffset? LastActivity { get; init; }
}

/// <summary>One column's size; position is the column's 0-based display index, because array order is display order.</summary>
public sealed record ColumnSummary(string Id, string Title, int Position, int CardCount, int ArchivedCount);

/// <summary>total is open plus archived; open means not archived, whatever column the card sits in.</summary>
public sealed record CardTotals(int Total, int Open, int Archived);

public sealed record AcceptanceTotals(int Met, int Total);

/// <summary>
/// The read-only half of the board store the overview uses. It computes counts from one read of board.json and the
/// tail of history.jsonl and returns nothing else, so the caller never holds a card. It never writes, never bumps a
/// version and never creates a board file.
/// </summary>
public sealed partial class BoardStore {
	/// <summary>The tail read: a history line is small, so this covers the newest entries without scanning a long file.</summary>
	const int HistoryWindow = 64 * 1024;

	/// <summary>
	/// The board's counts for one project, or null when the project has no board at all. A board that exists but
	/// cannot be read throws (a <see cref="BoardException"/>, <see cref="JsonException"/> or I/O error), so the caller
	/// can report that project as unavailable instead of failing every other project's read.
	/// </summary>
	public BoardSummary? Summarize(string projectId) {
		var project = RequireProject(projectId);
		if(!HasBoard(project)) return null;
		var board = Load(project);
		var cards = board.Cards;
		var open = cards.Where(c => !c.Archived).ToList();
		var updatedAt = cards.Count == 0 ? (DateTimeOffset?) null : cards.Max(c => c.UpdatedAt);
		return new BoardSummary {
			Version = board.Version,
			UpdatedAt = updatedAt,
			Columns = board.Columns.Select((column, position) => new ColumnSummary(
				column.Id, column.Title, position,
				cards.Count(c => c.ColumnId == column.Id && !c.Archived),
				cards.Count(c => c.ColumnId == column.Id && c.Archived))).ToList(),
			Cards = new CardTotals(cards.Count, open.Count, cards.Count - open.Count),
			Acceptance = new AcceptanceTotals(
				open.Sum(c => c.Acceptance.Count(a => string.Equals(a.State, BoardStates.Met, StringComparison.OrdinalIgnoreCase))),
				open.Sum(c => c.Acceptance.Count)),
			BlockingDecisions = cards.Sum(c => c.Decisions.Count(d => d.State == BoardStates.Open && d.Blocking)),
			LastActivity = Newest(LastHistoryAt(project), updatedAt),
		};
	}

	/// <summary>Whether the project has a board file, which is the only meaning of "has a board"; nothing is created.</summary>
	static bool HasBoard(Project project) {
		var dir = BoardDirectory(project);
		// A linked board directory would read outside the project: that board is unreadable, not absent.
		RequireDirectory(dir);
		var path = Path.Combine(dir, "board.json");
		if(new FileInfo(path).LinkTarget != null) throw new BoardStorageException("The board file cannot be a link.");
		return File.Exists(path);
	}

	/// <summary>
	/// When the board last changed at all, from the newest readable line at the end of history.jsonl. Only a bounded
	/// tail is read, so a long history stays cheap; an absent, linked, truncated or damaged history simply has no
	/// time to report, and nothing is repaired or created.
	/// </summary>
	static DateTimeOffset? LastHistoryAt(Project project) {
		var path = Path.Combine(BoardDirectory(project), "history.jsonl");
		try {
			var info = new FileInfo(path);
			if(!info.Exists || info.LinkTarget != null) return null;
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			var start = Math.Max(0, stream.Length - HistoryWindow);
			stream.Seek(start, SeekOrigin.Begin);
			var buffer = new byte[stream.Length - start];
			var read = 0;
			while(read < buffer.Length) {
				var count = stream.Read(buffer, read, buffer.Length - read);
				if(count == 0) break;
				read += count;
			}
			var lines = Encoding.UTF8.GetString(buffer, 0, read).Split('\n');
			// A window that starts mid-line leaves a fragment first; it cannot be the newest line, so skip it.
			for(var i = lines.Length - 1; i >= (start > 0 ? 1 : 0); i--) {
				var line = lines[i].Trim();
				if(line.Length == 0) continue;
				try {
					if(JsonIO.Deserialize<BoardHistoryEntry>(line) is { } entry) return entry.At;
				} catch(JsonException) {
					// A crash mid-append can leave a torn last line; the entry before it still says when the board moved.
				}
			}
			return null;
		} catch(Exception e) when(e is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	static DateTimeOffset? Newest(DateTimeOffset? a, DateTimeOffset? b) =>
		a is null ? b : b is null ? a : a > b ? a : b;
}
