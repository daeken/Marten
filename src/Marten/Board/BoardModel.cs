using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Marten.Agents;

namespace Marten.Board;

/// <summary>The history actions in docs/kanban.md. Free text is not accepted here: the UI groups on these.</summary>
public static class BoardActions {
	public const string CardCreate = "card.create";
	public const string CardUpdate = "card.update";
	public const string CardMove = "card.move";
	public const string CardArchive = "card.archive";
	public const string CardRestore = "card.restore";
	public const string ColumnCreate = "column.create";
	public const string ColumnUpdate = "column.update";
	public const string ColumnMove = "column.move";
	public const string ColumnDelete = "column.delete";
	public const string DecisionAsk = "decision.ask";
	public const string DecisionAnswer = "decision.answer";
	public const string EvidenceAdd = "evidence.add";
	public const string WorkAttach = "work.attach";
	/// <summary>Not in docs/kanban.md's list: detaching is a mutation, so it needs an action of its own.</summary>
	public const string WorkDetach = "work.detach";
}

/// <summary>Stored strings rather than enums, so a board written by a newer build still reads.</summary>
public static class BoardStates {
	public const string Pending = "pending";
	public const string Met = "met";
	public const string Open = "open";
	public const string Answered = "answered";
}

public static class BoardDefaults {
	/// <summary>Sparse card positions leave room for a single-card move without rewriting the column.</summary>
	public const int PositionStep = 1024;
	public const int MaxPosition = 1_000_000_000;
	public const int Schema = 1;

	public static IReadOnlyList<BoardColumn> Columns { get; } = [
		new() { Id = "col-backlog", Title = "Backlog", Role = "backlog" },
		new() { Id = "col-pending", Title = "Pending", Role = "pending" },
		new() { Id = "col-progress", Title = "In Progress", Role = "progress" },
		new() { Id = "col-blocked", Title = "Blocked", Role = "blocked" },
		new() { Id = "col-done", Title = "Completed", Role = "done" },
	];
}

/// <summary>board.json: one board per project, replaced atomically, version bumped per accepted mutation.</summary>
public sealed record BoardSnapshot {
	public int Schema { get; init; } = BoardDefaults.Schema;
	public int Version { get; init; }
	/// <summary>Array order is display order.</summary>
	public List<BoardColumn> Columns { get; init; } = [];
	public List<BoardCard> Cards { get; init; } = [];
}

public sealed record BoardColumn {
	public string Id { get; init; } = "";
	public string Title { get; init; } = "";
	/// <summary>Optional free text. Nothing about it changes execution behaviour.</summary>
	public string? Role { get; init; }
}

public sealed record BoardCard {
	public string Id { get; init; } = "";
	public string ColumnId { get; init; } = "";
	public int Position { get; init; }
	public string Title { get; init; } = "";
	public string? Description { get; init; }
	public string? Spec { get; init; }
	public List<AcceptanceItem> Acceptance { get; init; } = [];
	/// <summary>Lower is more important; null when unset.</summary>
	public int? Priority { get; init; }
	public List<string> Labels { get; init; } = [];
	public List<BoardLink> Links { get; init; } = [];
	public List<CardDependency> Dependencies { get; init; } = [];
	public string? ParentId { get; init; }
	public string? Progress { get; init; }
	public List<EvidenceItem> Evidence { get; init; } = [];
	public List<DecisionItem> Decisions { get; init; } = [];
	public List<WorkItem> Work { get; init; } = [];
	/// <summary>Advisory only; no enforcement lives here.</summary>
	public Budget? Budget { get; init; }
	public bool Archived { get; init; }
	public DateTimeOffset CreatedAt { get; init; }
	public string CreatedBy { get; init; } = "";
	public DateTimeOffset UpdatedAt { get; init; }
	public string UpdatedBy { get; init; } = "";
}

[JsonConverter(typeof(AcceptanceItemConverter))]
public sealed record AcceptanceItem {
	public string Id { get; init; } = "";
	public string Text { get; init; } = "";
	public string State { get; init; } = BoardStates.Pending;
}

/// <summary>Accepts both criterion objects and plain strings, because tools and the UI send both.</summary>
public sealed class AcceptanceItemConverter : JsonConverter<AcceptanceItem> {
	public override AcceptanceItem Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
		if(reader.TokenType == JsonTokenType.String) return new AcceptanceItem { Text = reader.GetString() ?? "" };
		if(reader.TokenType != JsonTokenType.StartObject) throw new JsonException("An acceptance criterion must be a string or an object.");
		// JsonDocument keeps every wrong token kind a JsonException, which the request binder turns into 400.
		using var document = JsonDocument.ParseValue(ref reader);
		return new AcceptanceItem {
			Id = Field(document.RootElement, "id") ?? "",
			Text = Field(document.RootElement, "text") ?? "",
			State = Field(document.RootElement, "state") ?? "",
		};

		static string? Field(JsonElement root, string name) {
			foreach(var property in root.EnumerateObject())
				if(string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
					return property.Value.ValueKind switch {
						JsonValueKind.String => property.Value.GetString(),
						JsonValueKind.Null or JsonValueKind.Undefined => null,
						_ => throw new JsonException($"An acceptance criterion's \"{name}\" must be a string."),
					};
			return null;
		}
	}

	public override void Write(Utf8JsonWriter writer, AcceptanceItem value, JsonSerializerOptions options) {
		writer.WriteStartObject();
		writer.WriteString("id", value.Id);
		writer.WriteString("text", value.Text);
		writer.WriteString("state", value.State);
		writer.WriteEndObject();
	}
}

public sealed record BoardLink {
	public string Kind { get; init; } = "";
	public string Target { get; init; } = "";
	public string? Title { get; init; }
}

public sealed record CardDependency {
	public string CardId { get; init; } = "";
	public string Kind { get; init; } = "blocks";
}

public sealed record EvidenceItem {
	public string Id { get; init; } = "";
	public string Kind { get; init; } = "";
	public string Target { get; init; } = "";
	public string? Summary { get; init; }
	public DateTimeOffset At { get; init; }
	public string? By { get; init; }
	/// <summary>
	/// Marten appended this itself, because a task's completion check passed, rather than a person or an agent adding
	/// it. Written as <c>automatic: true</c> only on those items, so a client can tell them from hand-added evidence.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool Automatic { get; init; }
}

public sealed record DecisionOption {
	public string Label { get; init; } = "";
	public string? Description { get; init; }
}

public sealed record DecisionItem {
	public string Id { get; init; } = "";
	public string Question { get; init; } = "";
	public string? Context { get; init; }
	public List<DecisionOption> Options { get; init; } = [];
	public string? Recommendation { get; init; }
	public bool Blocking { get; init; }
	public string State { get; init; } = BoardStates.Open;
	/// <summary>The chosen option's label, the free-text answer, or both joined; null while open.</summary>
	public string? Answer { get; init; }
	public DateTimeOffset At { get; init; }
}

public sealed record WorkItem {
	/// <summary>Whose work it is: the agent that attached it, or the agent a work item of kind agent names.</summary>
	public string AgentId { get; init; } = "";
	/// <summary>The task number on <see cref="AgentId"/>'s list, also mirrored here so phase-1 items keep reading.</summary>
	public string? Task { get; init; }
	public string? Note { get; init; }
	/// <summary>One of <see cref="BoardWorkKinds"/>; null on an item attached before card_work existed.</summary>
	public string? Kind { get; init; }
	/// <summary>The work itself: a task number, session or agent id, commit sha, pull request number or URL.</summary>
	public string? Target { get; init; }
	public string? Title { get; init; }
	/// <summary>
	/// The title of the task this item names, filled in by the board when it serves the card and never stored, so an
	/// item naming an unknown agent or a deleted task simply has none.
	/// </summary>
	public string? TaskTitle { get; init; }
	/// <summary>
	/// The agent this item names as it is right now, filled in by the board when it serves the card and never stored, so
	/// an item naming an unknown or closed agent simply has none.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
	public AgentStatusView? AgentStatus { get; init; }
	public DateTimeOffset At { get; init; }
}

/// <summary>
/// One work item's agent, as the card serves it: its live status, its status line if it has one, and the title of the task
/// it is on now, if any. Read-only and derived; the board never stores it.
/// </summary>
public sealed record AgentStatusView {
	public AgentStatus Status { get; init; }
	public string? Detail { get; init; }
	/// <summary>The first open task on the agent's list, which is the one it is on; null when it has none.</summary>
	public string? Task { get; init; }
}

/// <summary>
/// The kinds of work a card records, stored as strings so a board written by a newer build still reads. An item is
/// identified by its kind and target: attaching the same pair twice is the same association.
/// </summary>
public static class BoardWorkKinds {
	public const string Task = "task", Session = "session", Agent = "agent", Commit = "commit", Pr = "pr", Url = "url";

	/// <summary>In the order the tools document them.</summary>
	public static IReadOnlyList<string> All { get; } = [Task, Session, Agent, Commit, Pr, Url];

	public static string List => string.Join(", ", All);

	/// <summary>The stored form of a kind argument, or null when it is not one of the six.</summary>
	public static string? Normalize(string? kind) {
		var text = (kind ?? "").Trim().ToLowerInvariant();
		return All.Contains(text, StringComparer.Ordinal) ? text : null;
	}

	/// <summary>
	/// Whether the item already is this kind and target. A phase 1 item carries only an agent, a task and a note, so it
	/// never matches: there is nothing to detach it by, and the two shapes stay distinct on the card.
	/// </summary>
	public static bool Same(WorkItem item, string kind, string target) =>
		item.Kind is { Length: > 0 } itemKind &&
		string.Equals(itemKind, kind, StringComparison.OrdinalIgnoreCase) &&
		string.Equals((item.Target ?? "").Trim(), target, StringComparison.OrdinalIgnoreCase);

	/// <summary>Whether the item names this agent's task, in either the card_work or the phase-1 shape.</summary>
	public static bool NamesTask(WorkItem item, string agentId, int taskId) =>
		string.Equals(item.AgentId, agentId, StringComparison.Ordinal) && NamedTask(item) == taskId;

	/// <summary>
	/// The task number an item names, in either the card_work or the phase-1 shape; null when it names none. A stored
	/// target is already the bare number, but a hand-written board may carry a leading #, so that is tolerated.
	/// </summary>
	public static int? NamedTask(WorkItem item) {
		if(item.Kind is { Length: > 0 } kind && !string.Equals(kind, Task, StringComparison.OrdinalIgnoreCase)) return null;
		var named = (item.Kind == null ? item.Task : item.Target ?? item.Task)?.Trim().TrimStart('#');
		return int.TryParse(named, NumberStyles.None, CultureInfo.InvariantCulture, out var taskId) ? taskId : null;
	}
}

public sealed record Budget {
	public decimal? MaxUsd { get; init; }
}

/// <summary>One line of history.jsonl. Exactly these keys are written.</summary>
public sealed record BoardHistoryEntry {
	public DateTimeOffset At { get; init; }
	public string Actor { get; init; } = "";
	public string Action { get; init; } = "";
	public string? CardId { get; init; }
	public string Summary { get; init; } = "";
	public string? Reason { get; init; }
	public int Version { get; init; }
}

/// <summary>A history entry with its stable 1-based line number, the pagination cursor.</summary>
public sealed record BoardHistoryItem(int Seq, BoardHistoryEntry Entry);

public sealed record HistoryPage(List<BoardHistoryItem> Entries, bool HasOlder);

/// <summary>Distinguishes "unset" from "explicitly null", because null clears an optional card field.</summary>
public readonly record struct Optional<T>(bool Set, T? Value) {
	public static Optional<T> Of(T? value) => new(true, value);
}

public class BoardException(string message) : Exception(message);

/// <summary>The project or card named in the route does not exist.</summary>
public sealed class BoardNotFoundException(string message) : BoardException(message);

/// <summary>The body names a column, card, dependency or decision that is not on the board.</summary>
public sealed class BoardReferenceException(string message) : BoardException(message);

/// <summary>The request itself is unusable: a missing title, an unsatisfiable answer, and so on.</summary>
public sealed class BoardRequestException(string message) : BoardException(message);

/// <summary>The board or card changed since the caller read it.</summary>
public sealed class BoardVersionConflict(string message, int version) : BoardException(message) {
	public int Version { get; } = version;
}

/// <summary>The board's files could not be read or written safely: damaged JSON or a link where a file must be.</summary>
public sealed class BoardStorageException(string message) : BoardException(message);

// ---- Request bodies ----

public sealed record CardCreate {
	public string Title { get; init; } = "";
	public string? ColumnId { get; init; }
	public string? Description { get; init; }
	public string? Spec { get; init; }
	public List<AcceptanceItem>? Acceptance { get; init; }
	public int? Priority { get; init; }
	public List<string>? Labels { get; init; }
	public List<BoardLink>? Links { get; init; }
	public string? ParentId { get; init; }
}

/// <summary>Any mutable card field. Unset fields are untouched; set-to-null clears an optional field.</summary>
public sealed record CardPatch {
	public Optional<string> Title { get; init; }
	/// <summary>Moves the card to that column, appended after the cards already there.</summary>
	public Optional<string> ColumnId { get; init; }
	public Optional<string> Description { get; init; }
	public Optional<string> Spec { get; init; }
	public Optional<string> Progress { get; init; }
	public Optional<List<AcceptanceItem>> Acceptance { get; init; }
	public Optional<int?> Priority { get; init; }
	public Optional<List<string>> Labels { get; init; }
	public Optional<List<BoardLink>> Links { get; init; }
	public Optional<List<CardDependency>> Dependencies { get; init; }
	public Optional<string> ParentId { get; init; }
	public Optional<Budget> Budget { get; init; }
	public Optional<bool> Archived { get; init; }
	/// <summary>Recorded in history only; not a card field.</summary>
	public Optional<string> Reason { get; init; }
}

/// <summary>The body of a move. before/after are card ids in the destination column.</summary>
public sealed record CardMove {
	public string ColumnId { get; init; } = "";
	public int? Position { get; init; }
	public string? Before { get; init; }
	public string? After { get; init; }
	public int? ExpectedVersion { get; init; }
}

public sealed record CardArchive {
	public bool Archived { get; init; } = true;
}

public sealed record EvidenceAdd {
	public string Kind { get; init; } = "";
	public string Target { get; init; } = "";
	public string? Summary { get; init; }
}

public sealed record WorkAdd {
	public string AgentId { get; init; } = "";
	public string? Task { get; init; }
	public string? Note { get; init; }
}

/// <summary>One card_work item: what kind of work, the thing itself, and optionally a few words about it.</summary>
public sealed record WorkAttach {
	public string Kind { get; init; } = "";
	public string Target { get; init; } = "";
	public string? Title { get; init; }
}

/// <summary>
/// The body of a POST to a card's work route: phase 2b's <c>{kind, target, title?, detach?}</c>, with the phase 1
/// <c>{agentId, task, note}</c> still accepted so a client that predates kind and target keeps working.
/// </summary>
public sealed record WorkPost {
	public string? Kind { get; init; }
	public string? Target { get; init; }
	public string? Title { get; init; }
	public bool? Detach { get; init; }
	/// <summary>Names the work's owner with kind and target; the phase 1 attach on its own.</summary>
	public string? AgentId { get; init; }
	public string? Task { get; init; }
	public string? Note { get; init; }
}

public sealed record DecisionAsk {
	public string Question { get; init; } = "";
	public string? Context { get; init; }
	public List<DecisionOption> Options { get; init; } = [];
	public string? Recommendation { get; init; }
	public bool Blocking { get; init; }
}

/// <summary>choice is a 0-based index into the decision's options.</summary>
public sealed record DecisionAnswerInput {
	public int? Choice { get; init; }
	public string? Text { get; init; }
}

public sealed record ColumnCreate {
	public string Title { get; init; } = "";
	public string? Role { get; init; }
	/// <summary>0-based insertion index; past the end appends.</summary>
	public int? Position { get; init; }
}

public sealed record ColumnPatch {
	public Optional<string> Title { get; init; }
	public Optional<string> Role { get; init; }
	/// <summary>0-based insertion index, as for a new column.</summary>
	public Optional<int> Position { get; init; }
}

public sealed record ColumnMove {
	public int? Position { get; init; }
	public int? ExpectedVersion { get; init; }
}

public sealed record ColumnDelete {
	public string? TargetColumnId { get; init; }
	public int? ExpectedVersion { get; init; }
}
