using System.Text;
using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Board;
using Marten.Projects;

namespace Marten.Tools;

/// <summary>The caller, their project and the board store, once a board tool has established they may use it.</summary>
readonly record struct BoardCall(BoardAccess Store, Project Project, Agent Agent);

/// <summary>
/// Shared rules for the board tools: whose board a call may touch, the bounds on what comes back and
/// how a card reads as text. A tool resolves the caller's project; naming another project is refused.
/// Board access never grants spawning, messaging, spending or repository authority.
/// </summary>
static class BoardScope {
	internal const int DefaultLimit = 50, MaxLimit = 200, DetailHistory = 5;
	internal const int RowTitleChars = 120, RowProgressChars = 100, TextChars = 2000, ListItems = 20;

	/// <summary>The caller's project and the board store, or a refusal. A chat with no project has no board.</summary>
	internal static BoardCall Open(Func<AgentManager> manager, IToolContext ctx, JsonObject args) {
		var agent = ctx as Agent ?? throw new ToolException("Board tools need an agent.");
		var own = agent.Info.ProjectId;
		if(own == null)
			throw new ToolException("You have no project, so you have no board. Boards belong to projects; a chat that isn't in one can't read or change a board.");
		var m = manager();
		var project = m.GetProject(own) ?? throw new ToolException($"Your project ({own}) isn't loaded, so its board is unavailable right now.");
		if(args.OptString("project") is { Length: > 0 } requested) {
			requested = requested.Trim();
			if(requested == project.Info.Id || string.Equals(requested, project.Info.Name, StringComparison.OrdinalIgnoreCase))
				return new BoardCall(new BoardAccess(m), project, agent);
			var other = m.Projects.FirstOrDefault(p => p.Info.Id == requested || string.Equals(p.Info.Name, requested, StringComparison.OrdinalIgnoreCase));
			throw other != null
				? new ToolException($"Board tools only reach your own project's board. You're in {project.Info.Id}; {other.Info.Id} is a different project.")
				: new ToolException($"No project {requested}. Board tools only reach your own project's board ({project.Info.Id}).");
		}
		return new BoardCall(new BoardAccess(m), project, agent);
	}

	/// <summary>How the history log records this agent: its name, then its id.</summary>
	internal static string Actor(Agent agent) => $"{agent.Info.Name} ({agent.Info.Id})";

	/// <summary>A column id from an id or a title, or an error naming the columns.</summary>
	internal static string ColumnId(IReadOnlyList<(string Id, string Title)> columns, string text) {
		text = text.Trim();
		var byId = columns.FirstOrDefault(c => string.Equals(c.Id, text, StringComparison.OrdinalIgnoreCase));
		if(byId.Id != null) return byId.Id;
		var byTitle = columns.FirstOrDefault(c => string.Equals(c.Title, text, StringComparison.OrdinalIgnoreCase));
		if(byTitle.Id != null) return byTitle.Id;
		throw new ToolException($"No column {text}. Columns: {string.Join(", ", columns.Select(c => $"{c.Title} ({c.Id})"))}.");
	}

	internal static string? OneLine(string? text) =>
		string.IsNullOrWhiteSpace(text) ? null : string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();

	internal static string Clip(string? text, int max) {
		if(string.IsNullOrEmpty(text)) return "";
		return text.Length <= max ? text : text[..max] + $"… (+{text.Length - max:N0} chars)";
	}

	internal static string When(DateTimeOffset value) => value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm'Z'");
	internal static string When(DateTimeOffset? value) => value is { } v ? When(v) : "unknown";

	/// <summary>An optional list of strings; null when the argument is absent or null.</summary>
	internal static List<string>? Strings(JsonObject args, string name) =>
		args[name] is JsonArray array
			? array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).ToList()
			: null;

	internal static bool? Flag(JsonObject args, string name) => args[name] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

	/// <summary>A schema for an optional array of strings.</summary>
	internal static JsonObject StringList(string description, string item) => new() {
		["type"] = new JsonArray("array", "null"), ["items"] = Schema.Str(item), ["description"] = description,
	};

	/// <summary>An acceptance criterion as the caller gives it: its text, and a state when it said one.</summary>
	internal readonly record struct AcceptanceInput(string Text, bool? Met);

	/// <summary>
	/// An acceptance list where each item is a criterion string or <c>{"text": "…", "state": "met"}</c>. Null when
	/// the argument is absent or null; a state the tool does not know is an error rather than a silent pending.
	/// </summary>
	internal static IReadOnlyList<AcceptanceInput>? Acceptance(JsonObject args, string name) {
		if(args[name] is not JsonArray array) return null;
		var result = new List<AcceptanceInput>();
		foreach(var node in array) {
			if(node is JsonValue value && value.TryGetValue<string>(out var text)) {
				if(text.Trim().Length > 0) result.Add(new AcceptanceInput(text.Trim(), null));
				continue;
			}
			if(node is not JsonObject item)
				throw new ToolException("Each acceptance criterion is either its text or an object {\"text\": \"…\", \"state\": \"met\"}.");
			var criterion = item["text"] is JsonValue t && t.TryGetValue<string>(out var body) ? body.Trim() : "";
			if(criterion.Length == 0) throw new ToolException("Every acceptance criterion needs text.");
			result.Add(new AcceptanceInput(criterion, ParsedState(item["state"], criterion)));
		}
		return result;
	}

	/// <summary>The state a criterion was given, or null for none. met/yes/true close a criterion; pending is open.</summary>
	static bool? ParsedState(JsonNode? node, string criterion) {
		if(node == null) return null;
		if(node is not JsonValue value)
			throw new ToolException($"Give the acceptance state of \"{criterion}\" as the word \"met\" or \"pending\".");
		if(value.TryGetValue<bool>(out var closed)) return closed;
		if(!value.TryGetValue<string>(out var raw))
			throw new ToolException($"Give the acceptance state of \"{criterion}\" as the word \"met\" or \"pending\".");
		return raw.Trim().ToLowerInvariant() switch {
			"" or "pending" or "open" or "todo" or "no" or "false" => false,
			"met" or "done" or "complete" or "completed" or "yes" or "true" => true,
			_ => throw new ToolException($"Unknown acceptance state \"{raw}\" on \"{criterion}\": use \"met\" or \"pending\"."),
		};
	}

	/// <summary>
	/// A schema for an optional acceptance list that also takes a per-criterion state. Strict schemas reject
	/// <c>oneOf</c>, so the item is one object shape and a bare string is still accepted by the parser: an agent
	/// always sends both fields, and a hand-written call may send just the text.
	internal static JsonObject AcceptanceList(string description) => new() {
		["type"] = new JsonArray("array", "null"),
		["items"] = new JsonObject {
			["type"] = "object",
			["description"] = "One criterion and its state.",
			["properties"] = new JsonObject {
				["text"] = Schema.Str("The criterion, one per item."),
				["state"] = Schema.Enum("\"pending\" for a new criterion; \"met\" only when something checkable backs it.", "pending", "met"),
			},
			["required"] = new JsonArray("text", "state"),
			["additionalProperties"] = false,
		},
		["description"] = description,
	};

	/// <summary>A schema for an optional boolean.</summary>
	internal static JsonObject NullableFlag(string description) => new() {
		["type"] = new JsonArray("boolean", "null"), ["description"] = description,
	};

	internal static string Columns(IReadOnlyList<(string Id, string Title)> columns) => string.Join(", ", columns.Select(c => c.Title));

	/// <summary>One card summary as a line, starting with the id so the model can act on it.</summary>
	internal static string Line(CardText card) {
		var facts = new List<string>();
		if(card.Priority is { } priority) facts.Add($"p{priority}");
		if(card.AcceptanceTotal > 0) facts.Add($"{card.AcceptanceMet}/{card.AcceptanceTotal} acceptance");
		if(card.Labels.Count > 0) facts.Add("labels: " + string.Join(",", card.Labels));
		if(card.BlockingDecisions == 1) facts.Add("blocking decision");
		else if(card.BlockingDecisions > 1) facts.Add($"{card.BlockingDecisions} blocking decisions");
		if(card.Dependencies.Count > 0) facts.Add(card.Dependencies.Count == 1 ? "1 dependency" : $"{card.Dependencies.Count} dependencies");
		if(card.Archived) facts.Add("archived");
		if(OneLine(card.Progress) is { } progress) facts.Add("progress: " + Clip(progress, RowProgressChars));
		var line = $"- {card.Id} [{card.ColumnTitle ?? card.ColumnId}] {Clip(OneLine(card.Title), RowTitleChars)}";
		return facts.Count == 0 ? line : line + " — " + string.Join(" · ", facts);
	}

	/// <summary>A whole card: what it is, what backs it, what it waits on, and its recent history.</summary>
	internal static string Detail(Project project, CardText card) {
		var sb = new StringBuilder();
		sb.Append($"{card.Id} {OneLine(card.Title)}\n");
		var facts = new List<string> { $"column: {card.ColumnTitle ?? card.ColumnId}" };
		if(card.Position is { } position) facts.Add($"position {position}");
		if(card.Priority is { } priority) facts.Add($"priority {priority}");
		if(card.Labels.Count > 0) facts.Add("labels: " + string.Join(", ", card.Labels));
		facts.Add($"updated {When(card.UpdatedAt)}{(card.UpdatedBy is { Length: > 0 } by ? $" by {by}" : "")}");
		if(card.Archived) facts.Add("archived");
		if(card.ParentId is { Length: > 0 } parent) facts.Add($"child of {parent}");
		sb.Append(string.Join(" · ", facts)).Append('\n');
		if(card.AcceptanceTotal > 0 || card.Acceptance.Count > 0)
			sb.Append($"acceptance: {card.AcceptanceMet}/{card.AcceptanceTotal} met\n");
		foreach(var criterion in card.Acceptance.Take(ListItems)) sb.Append("- ").Append(criterion).Append('\n');
		if(card.Acceptance.Count > ListItems) sb.Append($"[…{card.Acceptance.Count - ListItems} more acceptance criteria]\n");
		var pointer = Path.Combine(project.Directory, "board", "board.json");
		Block(sb, "description", card.Description, pointer);
		Block(sb, "spec", card.Spec, pointer);
		Block(sb, "progress", card.Progress, pointer);
		Section(sb, "links", card.Links);
		if(card.Dependencies.Count > 0) sb.Append("dependencies: ").Append(string.Join(", ", card.Dependencies)).Append('\n');
		Section(sb, $"decisions ({card.Decisions.Count}, {card.BlockingDecisions} blocking)", card.Decisions, always: true);
		Section(sb, "evidence", card.Evidence);
		Section(sb, "work", card.Work);
		Section(sb, "history", card.History);
		return sb.ToString().TrimEnd();
	}

	static void Block(StringBuilder sb, string label, string? text, string pointer) {
		if(string.IsNullOrWhiteSpace(text)) return;
		if(text.Length <= TextChars) {
			sb.Append(label).Append(": ").Append(text.TrimEnd()).Append('\n');
			return;
		}
		sb.Append(label).Append(": ").Append(text[..TextChars].TrimEnd()).Append('\n');
		sb.Append($"[…{text.Length - TextChars:N0} more characters; the full text is in {pointer}]\n");
	}

	static void Section(StringBuilder sb, string label, IReadOnlyList<string> items, bool always = false) {
		if(items.Count == 0 && !always) return;
		sb.Append(label).Append(":");
		if(items.Count == 0) {
			sb.Append(" none\n");
			return;
		}
		sb.Append('\n');
		foreach(var item in items.Take(ListItems)) sb.Append("- ").Append(item).Append('\n');
		if(items.Count > ListItems) sb.Append($"[…{items.Count - ListItems} more]\n");
	}
}

/// <summary>A card as the tools print it. A summary read leaves the detail fields empty.</summary>
sealed record CardText {
	public required string Id { get; init; }
	public required string ColumnId { get; init; }
	public string? ColumnTitle { get; init; }
	public required string Title { get; init; }
	public int? Position { get; init; }
	public int? Priority { get; init; }
	public IReadOnlyList<string> Labels { get; init; } = [];
	public int AcceptanceMet { get; init; }
	public int AcceptanceTotal { get; init; }
	public bool Archived { get; init; }
	public DateTimeOffset? UpdatedAt { get; init; }
	public string? UpdatedBy { get; init; }
	public string? Progress { get; init; }
	public string? ParentId { get; init; }
	public int BlockingDecisions { get; init; }
	public IReadOnlyList<string> Dependencies { get; init; } = [];
	public IReadOnlyList<string> Acceptance { get; init; } = [];
	public string? Description { get; init; }
	public string? Spec { get; init; }
	public IReadOnlyList<string> Links { get; init; } = [];
	public IReadOnlyList<string> Evidence { get; init; } = [];
	public IReadOnlyList<string> Decisions { get; init; } = [];
	public IReadOnlyList<string> Work { get; init; } = [];
	public IReadOnlyList<string> History { get; init; } = [];
}

/// <summary>
/// <see cref="Marten.Board"/> narrowed to what these tools do. Store failures become tool errors and
/// a stale version becomes one refusal naming the current version, never a blind retry.
/// </summary>
sealed class BoardAccess(AgentManager manager) {
	BoardStore Store => manager.Boards ?? throw new ToolException("This build has no board store, so the project board is unavailable.");

	public (int Version, IReadOnlyList<(string Id, string Title)> Columns, IReadOnlyList<CardText> Cards) Read(string projectId, bool includeArchived) {
		var board = Translate(() => Store.Read(projectId, includeArchived));
		return (board.Version, board.Columns.Select(c => (c.Id, c.Title)).ToList(),
			board.Cards.Select(c => Map(c, Title(board.Columns, c.ColumnId))).ToList());
	}

	/// <summary>One card in full, including its recent history and its column's title.</summary>
	public CardText Card(string projectId, string cardId) {
		var board = Translate(() => Store.Read(projectId, true));
		var card = Translate(() => Store.Card(projectId, cardId)) ?? throw new ToolException($"No card {cardId} on this board.");
		// Resolve the live title and status of the work the card names, so a reader sees it as it is; nothing is stored.
		card = Store.WithLiveWork(card);
		var history = Translate(() => Store.History(projectId, cardId, BoardScope.DetailHistory, null)).Entries;
		return Map(card, Title(board.Columns, card.ColumnId), history);
	}

	public CardText Create(string projectId, string title, string? columnId, string? description, IReadOnlyList<BoardScope.AcceptanceInput>? acceptance, Agent actor) =>
		Map(Translate(() => Store.CreateCard(projectId, new CardCreate {
			Title = title, ColumnId = columnId, Description = description,
			Acceptance = acceptance?.Select(item => new AcceptanceItem { Text = item.Text, State = item.Met == true ? BoardStates.Met : BoardStates.Pending }).ToList(),
		}, BoardScope.Actor(actor))));

	/// <summary>
	/// A replacement acceptance list, merged into what the card already has so a criterion the caller kept keeps its id
	/// and its met state. Callers replace the list wholesale; matching is by trimmed, case-insensitive text.
	/// </summary>
	public CardText Patch(string projectId, string cardId, string? title, string? description, string? spec,
		IReadOnlyList<BoardScope.AcceptanceInput>? acceptance, int? priority, IReadOnlyList<string>? labels, string? progress, string? columnId,
		DateTimeOffset? expectedUpdatedAt, Agent actor) {
		var merged = acceptance == null
			? default
			: Optional<List<AcceptanceItem>>.Of(MergeAcceptance(Translate(() => Store.Card(projectId, cardId))?.Acceptance ?? [], acceptance));
		return Map(Translate(() => Store.PatchCard(projectId, cardId, new CardPatch {
			Title = Set(title), Description = Set(description), Spec = Set(spec), Progress = Set(progress),
			ColumnId = columnId == null ? default : Optional<string>.Of(columnId),
			Acceptance = merged,
			Priority = priority == null ? default : Optional<int?>.Of(priority),
			Labels = labels == null ? default : Optional<List<string>>.Of(labels.ToList()),
		}, null, expectedUpdatedAt, BoardScope.Actor(actor)), cardId));
	}

	/// <summary>
	/// The new list in the caller's order: a criterion matching an existing one by trimmed, case-insensitive text keeps that
	/// criterion's id and, unless the caller named a state, its state; anything else starts pending with a new id.
	/// </summary>
	static List<AcceptanceItem> MergeAcceptance(IReadOnlyList<AcceptanceItem> existing, IReadOnlyList<BoardScope.AcceptanceInput> acceptance) {
		var available = existing.ToList();
		var result = new List<AcceptanceItem>(acceptance.Count);
		foreach(var item in acceptance) {
			var match = available.FirstOrDefault(e => Same(e.Text, item.Text));
			if(match != null) available.Remove(match);
			result.Add(new AcceptanceItem {
				Id = match?.Id ?? "",
				Text = item.Text,
				State = item.Met switch {
					true => BoardStates.Met,
					false => BoardStates.Pending,
					null => string.IsNullOrWhiteSpace(match?.State) ? BoardStates.Pending : match.State,
				},
			});
		}
		return result;
	}

	static bool Same(string? left, string? right) =>
		string.Equals((left ?? "").Trim(), (right ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

	public CardText Move(string projectId, string cardId, string columnId, int? position, int? expectedVersion, Agent actor) =>
		Map(Translate(() => Store.MoveCard(projectId, cardId, columnId, position, expectedVersion, BoardScope.Actor(actor)), cardId));

	public CardText Archive(string projectId, string cardId, bool archived, Agent actor) =>
		Map(Translate(() => Store.SetArchived(projectId, cardId, archived, BoardScope.Actor(actor)), cardId));

	/// <summary>One agent message on a card's thread, authored as the calling agent.</summary>
	public ThreadMessage Reply(string projectId, string cardId, string author, string text) =>
		Translate(() => Store.Append(projectId, cardId, ThreadRoles.Agent, author, text));

	public CardText Evidence(string projectId, string cardId, string kind, string target, string? summary, Agent actor) =>
		Map(Translate(() => Store.AddEvidence(projectId, cardId, new EvidenceAdd { Kind = kind, Target = target, Summary = summary }, BoardScope.Actor(actor)), cardId));

	/// <summary>Attach one work item, and say whether the card already listed it.</summary>
	public (CardText Card, bool Changed) AttachWork(string projectId, string cardId, WorkAttach add, Agent actor) {
		var (card, changed) = Translate(() => Store.AttachWork(projectId, cardId, add, actor.Info.Id, BoardScope.Actor(actor)), cardId);
		return (Map(card), changed);
	}

	/// <summary>Detach the one matching work item, and say whether the card carried it.</summary>
	public (CardText Card, bool Changed) DetachWork(string projectId, string cardId, WorkAttach work, Agent actor) {
		var (card, changed) = Translate(() => Store.DetachWork(projectId, cardId, work, BoardScope.Actor(actor)), cardId);
		return (Map(card), changed);
	}

	public CardText Decide(string projectId, string cardId, string question, IReadOnlyList<string> options, string? recommendation, bool blocking, Agent actor) =>
		Map(Translate(() => Store.AskDecision(projectId, cardId, new DecisionAsk {
			Question = question, Recommendation = recommendation, Blocking = blocking,
			Options = options.Select(label => new DecisionOption { Label = label }).ToList(),
		}, BoardScope.Actor(actor)), cardId));

	/// <summary>Store failures as tool errors. A stale version is reported with its current version, not retried.</summary>
	static T Translate<T>(Func<T> call, string? cardId = null) {
		try { return call(); }
		catch(BoardVersionConflict e) {
			throw new ToolException($"Not changed: {e.Message} The board is now v{e.Version}. " +
				$"Read the card again with board_read{(cardId != null ? $" cardId={cardId}" : "")}, then reapply what still applies.");
		}
		catch(BoardException e) { throw new ToolException(e.Message); }
	}

	static Optional<string> Set(string? value) => value == null ? default : Optional<string>.Of(value);

	static string? Title(IReadOnlyList<BoardColumn> columns, string columnId) =>
		columns.FirstOrDefault(c => c.Id == columnId)?.Title;

	static CardText Map(BoardCard card, string? columnTitle = null, IReadOnlyList<BoardHistoryItem>? history = null) => new() {
		Id = card.Id, ColumnId = card.ColumnId, ColumnTitle = columnTitle, Title = card.Title,
		Position = card.Position, Priority = card.Priority, Labels = card.Labels,
		AcceptanceMet = card.Acceptance.Count(a => Met(a.State)), AcceptanceTotal = card.Acceptance.Count,
		Archived = card.Archived, UpdatedAt = card.UpdatedAt, UpdatedBy = card.UpdatedBy, Progress = card.Progress,
		ParentId = card.ParentId,
		BlockingDecisions = card.Decisions.Count(d => d.Blocking && string.Equals(d.State, BoardStates.Open, StringComparison.OrdinalIgnoreCase)),
		Dependencies = card.Dependencies.Select(d => $"{d.CardId} {d.Kind}").ToList(),
		Acceptance = card.Acceptance.Select(a => $"{State(a.State)} {a.Id}: {a.Text}").ToList(),
		Description = card.Description, Spec = card.Spec,
		Links = card.Links.Select(l => $"{l.Kind}: {l.Target}{(l.Title is { Length: > 0 } t ? $" ({t})" : "")}").ToList(),
		Evidence = card.Evidence.Select(e => $"{(e.Automatic ? "automatic " : "")}{e.Kind} {e.Target}{(e.Summary is { Length: > 0 } s ? $": {BoardScope.Clip(BoardScope.OneLine(s), 300)}" : "")} (by {e.By}, {BoardScope.When(e.At)})").ToList(),
		Decisions = card.Decisions.Select(Decision).ToList(),
		Work = card.Work.Select(WorkLine).ToList(),
		History = history?.Select(h => $"{BoardScope.When(h.Entry.At)} {h.Entry.Actor}: {h.Entry.Action} — {h.Entry.Summary}").ToList() ?? [],
	};

	/// <summary>
	/// One work item: what it is, a few words on it, who it belongs to, how that agent is doing right now and when it was
	/// attached.
	/// </summary>
	static string WorkLine(WorkItem work) {
		string line;
		if(work.Kind is { Length: > 0 } kind) {
			line = $"{kind} {work.Target}";
			var title = BoardScope.OneLine(work.Title)
				?? (work.TaskTitle is { Length: > 0 } live ? BoardScope.OneLine(live) : null);
			if(title is { } shown) line += $" — {BoardScope.Clip(shown, BoardScope.RowTitleChars)}";
			// For a work item naming an agent the agent is the target, so only say "by" for anything else.
			if(work.AgentId is { Length: > 0 } owner && owner != work.Target) line += $" (by {owner})";
		} else {
			line = $"{work.AgentId}{(work.Task is { Length: > 0 } task ? $" task {task}" : "")}";
		}
		if(StatusText(work.AgentStatus) is { } status) line += $" [{status}]";
		if(BoardScope.OneLine(work.Note) is { } note) line += $": {BoardScope.Clip(note, BoardScope.RowProgressChars)}";
		return $"{line} ({BoardScope.When(work.At)})";
	}

	/// <summary>
	/// A live agent's status in a few words, with the task it is on and, unless the word already says it, its status line.
	/// Bounded like the rest of a work line: the task to a row title, the detail to a row's progress.
	/// </summary>
	static string? StatusText(AgentStatusView? status) {
		if(status == null) return null;
		var text = status.Status switch {
			AgentStatus.Idle => "idle",
			AgentStatus.Running => "working",
			AgentStatus.Paused => "paused",
			AgentStatus.Error => "error",
			AgentStatus.WaitingForQuota => "waiting for quota",
			AgentStatus.WaitingForSlot => "waiting for a slot",
			AgentStatus.WaitingForNetwork => "waiting for network",
			_ => "unknown",
		};
		if(status.Task is { Length: > 0 } task) text += $" — {BoardScope.Clip(BoardScope.OneLine(task) ?? task, BoardScope.RowTitleChars)}";
		if(BoardScope.OneLine(status.Detail) is { } detail && !detail.Contains(text, StringComparison.OrdinalIgnoreCase))
			text += $" ({BoardScope.Clip(detail, BoardScope.RowProgressChars)})";
		return text;
	}

	static bool Met(string state) => string.Equals((state ?? "").Trim(), BoardStates.Met, StringComparison.OrdinalIgnoreCase);
	static string State(string state) => Met(state) ? BoardStates.Met : BoardStates.Pending;

	static string Decision(DecisionItem decision) {
		var options = string.Join(" / ", decision.Options.Select(o => o.Label));
		var recommendation = decision.Recommendation is { Length: > 0 } r ? $"; recommended: {r}" : "";
		var answer = decision.Answer is { Length: > 0 } a ? $"; answered: {a}" : "";
		return $"{decision.Id} {(decision.Blocking ? "blocking " : "")}{decision.State}: {BoardScope.Clip(BoardScope.OneLine(decision.Question), 300)}" +
			$" — options: {options}{recommendation}{answer} (asked {BoardScope.When(decision.At)})";
	}
}
internal sealed class BoardReadTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "board_read";
	public string Name => ToolName;
	public string Description =>
		"Read this project's board: its columns and card summaries (id, column, title, priority, labels, acceptance progress, " +
		"blocking decisions, dependencies), in column order and position. Give cardId for one card in full: description, spec, " +
		"acceptance criteria, progress, evidence, decisions, associated work and recent history; a work line shows the task it " +
		"names and the live status of the agent it names. The board is the project's " +
		"human-level statement of intent; cards are outcomes, not work orders. Lists 50 cards unless you raise limit (at most 200); " +
		"narrow with column or label.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("column", Schema.Str("Only cards in this column, by id or title. Null for all columns.", nullable: true)),
		("label", Schema.Str("Only cards carrying this label. Null for all.", nullable: true)),
		("cardId", Schema.Str("One card's id, for that card in full. Null to list cards.", nullable: true)),
		("includeArchived", BoardScope.NullableFlag("Include archived cards. Null or false hides them.")),
		("limit", Schema.Int($"Most cards to list. Null for {BoardScope.DefaultLimit}; at most {BoardScope.MaxLimit}.", nullable: true)));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var projectId = call.Project.Info.Id;
		if(args.OptString("cardId") is { Length: > 0 } cardId)
			return Task.FromResult(new ToolOutput(BoardScope.Detail(call.Project, call.Store.Card(projectId, cardId.Trim()))));
		var includeArchived = BoardScope.Flag(args, "includeArchived") ?? false;
		var board = call.Store.Read(projectId, includeArchived);
		var columnFilter = args.OptString("column") is { Length: > 0 } column ? BoardScope.ColumnId(board.Columns, column) : null;
		var label = args.OptString("label")?.Trim();
		var limit = Math.Clamp(args.OptInt("limit") ?? BoardScope.DefaultLimit, 1, BoardScope.MaxLimit);
		var order = board.Columns.Select((c, i) => (c.Id, Index: i)).ToDictionary(x => x.Id, x => x.Index);
		var matching = board.Cards
			.Where(c => columnFilter == null || c.ColumnId == columnFilter)
			.Where(c => string.IsNullOrEmpty(label) || c.Labels.Contains(label, StringComparer.OrdinalIgnoreCase))
			.OrderBy(c => order.TryGetValue(c.ColumnId, out var index) ? index : int.MaxValue)
			.ThenBy(c => c.Position ?? 0)
			.ToList();
		var text = new StringBuilder();
		text.Append($"Board {projectId} (v{board.Version}) — {BoardScope.Columns(board.Columns)} ({board.Columns.Count} columns)\n");
		text.Append(matching.Count == 0
			? $"No cards {(columnFilter != null || label != null ? "match" : "yet")}{(includeArchived ? "" : "; archived cards hidden")}. Create one with card_create.\n"
			: $"{matching.Count} card{(matching.Count == 1 ? "" : "s")}, {(includeArchived ? "including archived" : "archived hidden")}; listing {Math.Min(limit, matching.Count)}.\n");
		foreach(var card in matching.Take(limit)) text.Append(BoardScope.Line(card)).Append('\n');
		if(matching.Count > limit)
			text.Append($"…and {matching.Count - limit} more. Raise limit (at most {BoardScope.MaxLimit}) or filter by column or label.\n");
		if(args.OptInt("limit") is { } asked && asked > BoardScope.MaxLimit)
			text.Append($"limit capped at {BoardScope.MaxLimit}.\n");
		return Task.FromResult(new ToolOutput(text.ToString().TrimEnd()));
	}
}

internal sealed class CardCreateTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_create";
	public string Name => ToolName;
	public string Description =>
		"Create a card on this project's board for a human-level outcome someone would recognise as done. Keep routine " +
		"implementation in tasks; the board carries intent. Title is required; description, acceptance criteria (one criterion " +
		"per item) and a starting column help place it. The new card's id comes back. A card never starts, stops or owns an agent.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("title", Schema.Str("What the outcome is, in a sentence.")),
		("column", Schema.Str("Starting column, by id or title. Null for the board's default.", nullable: true)),
		("description", Schema.Str("Markdown context: why, scope, links. Null for none.", nullable: true)),
		("acceptance", BoardScope.AcceptanceList("Acceptance criteria, one per item, each a string or {\"text\": \"…\", \"state\": \"met\"}; new criteria start pending. Null for none.")));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var title = args.ReqString("title").Trim();
		if(title.Length == 0) throw new ToolException("A card needs a title.");
		var column = args.OptString("column") is { Length: > 0 } c ? c.Trim() : null;
		var columnId = column == null ? null : BoardScope.ColumnId(call.Store.Read(call.Project.Info.Id, true).Columns, column);
		var card = call.Store.Create(call.Project.Info.Id, title, columnId, args.OptString("description"), BoardScope.Acceptance(args, "acceptance"), call.Agent);
		return Task.FromResult(new ToolOutput($"Created {card.Id} \"{BoardScope.OneLine(card.Title)}\"{(column is { Length: > 0 } ? $" in {column}" : "")}."));
	}
}

internal sealed class CardUpdateTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_update";
	public string Name => ToolName;
	public string Description =>
		"Change one card: title, description, spec, acceptance criteria, priority, labels, progress or column. The tool reads " +
		"the card first and sends the card version it read, so a human or agent edit you never saw is reported as a conflict with " +
		"the current version instead of being overwritten. Acceptance and labels replace the whole list: pass an empty list to clear " +
		"one. A criterion you leave with the same text keeps its id and its met state, so mark one met by repeating it as " +
		"{\"text\": \"…\", \"state\": \"met\"}. Give at least one field.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("title", Schema.Str("New title. Null to leave it.", nullable: true)),
		("description", Schema.Str("New markdown description; empty clears it. Null to leave it.", nullable: true)),
		("spec", Schema.Str("New markdown specification; empty clears it. Null to leave it.", nullable: true)),
		("acceptance", BoardScope.AcceptanceList("Replacement acceptance criteria, one per item; an empty list clears them. Null to leave them. " +
			"A criterion whose text is unchanged keeps its id and its met state; a new one starts pending. Give {\"text\": \"…\", \"state\": \"met\"} " +
			"to record a criterion you have evidence for.")),
		("priority", Schema.Int("Lower is more important. Null to leave it.", nullable: true)),
		("labels", BoardScope.StringList("Replacement labels; an empty list clears them. Null to leave them.", "A label.")),
		("progress", Schema.Str("Short markdown status: what is done and what is outstanding; empty clears it. Null to leave it.", nullable: true)),
		("column", Schema.Str("Move to this column, by id or title, at the end. Null to leave the column.", nullable: true)));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var title = args.OptString("title");
		var description = args.OptString("description");
		var spec = args.OptString("spec");
		var acceptance = BoardScope.Acceptance(args, "acceptance");
		var priority = args.OptInt("priority");
		var labels = BoardScope.Strings(args, "labels");
		var progress = args.OptString("progress");
		var column = args.OptString("column") is { Length: > 0 } c ? c.Trim() : null;
		if(title == null && description == null && spec == null && acceptance == null && priority == null && labels == null && progress == null && column == null)
			throw new ToolException("Give at least one field to change: title, description, spec, acceptance, priority, labels, progress or column.");
		if(title is { Length: 0 }) throw new ToolException("A card needs a title.");
		var call = BoardScope.Open(manager, ctx, args);
		var cardId = args.ReqString("cardId").Trim();
		var board = call.Store.Read(call.Project.Info.Id, true);
		var current = board.Cards.FirstOrDefault(c => c.Id == cardId) ?? throw new ToolException($"No card {cardId} on this board.");
		var columnId = column == null ? null : BoardScope.ColumnId(board.Columns, column);
		var changed = new List<string>();
		if(title != null) changed.Add("title");
		if(description != null) changed.Add("description");
		if(spec != null) changed.Add("spec");
		if(acceptance != null) changed.Add($"acceptance ({acceptance.Count})");
		if(priority != null) changed.Add($"priority {priority}");
		if(labels != null) changed.Add("labels");
		if(progress != null) changed.Add("progress");
		if(columnId != null) changed.Add($"column: {board.Columns.FirstOrDefault(x => x.Id == columnId).Title}");
		// One patch under the card's own version: an edit you never saw is refused, and a column change lands
		// with the rest of the update instead of as a second, unguarded mutation.
		var card = call.Store.Patch(call.Project.Info.Id, cardId, title, description, spec, acceptance, priority, labels, progress,
			columnId, current.UpdatedAt, call.Agent);
		return Task.FromResult(new ToolOutput($"Updated {card.Id}: {string.Join(", ", changed)}."));
	}
}

internal sealed class CardMoveTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_move";
	public string Name => ToolName;
	public string Description =>
		"Move a card to another column, optionally at a position within it (lower is earlier; null appends). Moving a card " +
		"changes no execution: it never starts, stops or cancels an agent. Board order is column order, then position.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("column", Schema.Str("Destination column, by id or title.")),
		("position", Schema.Int("Position within the column; lower is earlier. Null appends.", nullable: true)));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var cardId = args.ReqString("cardId").Trim();
		var board = call.Store.Read(call.Project.Info.Id, true);
		var current = board.Cards.FirstOrDefault(c => c.Id == cardId) ?? throw new ToolException($"No card {cardId} on this board.");
		var columnId = BoardScope.ColumnId(board.Columns, args.ReqString("column"));
		var columnTitle = board.Columns.FirstOrDefault(c => c.Id == columnId).Title;
		var card = call.Store.Move(call.Project.Info.Id, cardId, columnId, args.OptInt("position"), board.Version, call.Agent);
		return Task.FromResult(new ToolOutput($"Moved {card.Id} to {columnTitle}."));
	}
}

internal sealed class CardArchiveTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_archive";
	public string Name => ToolName;
	public string Description =>
		"Archive a finished or abandoned card, or restore it with archived false. Archived cards stay on the board and in its " +
		"history but are hidden from board_read unless includeArchived is set. Nothing is ever deleted.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("archived", BoardScope.NullableFlag("True or null to archive; false to restore.")));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var cardId = args.ReqString("cardId").Trim();
		var archived = BoardScope.Flag(args, "archived") ?? true;
		var card = call.Store.Archive(call.Project.Info.Id, cardId, archived, call.Agent);
		return Task.FromResult(new ToolOutput($"{(archived ? "Archived" : "Restored")} {card.Id} \"{BoardScope.OneLine(card.Title)}\"."));
	}
}

internal sealed class CardEvidenceTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_evidence";
	public string Name => ToolName;
	public string Description =>
		"Attach evidence to a card so what it claims is backed by something checkable: a commit, a test run, a file, a URL or " +
		"a note. Use it when you finish or verify a card, then record the outcome in progress and acceptance criteria.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("kind", Schema.Str("What the evidence is: commit, test, file, url, note or another short word.")),
		("target", Schema.Str("What to look at: a commit hash, test or command, path, URL, or the note itself.")),
		("summary", Schema.Str("One line on what it shows. Null for none.", nullable: true)));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var kind = args.ReqString("kind").Trim();
		var target = args.ReqString("target").Trim();
		if(kind.Length == 0 || target.Length == 0) throw new ToolException("Evidence needs a kind and a target.");
		var card = call.Store.Evidence(call.Project.Info.Id, args.ReqString("cardId").Trim(), kind, target, args.OptString("summary"), call.Agent);
		return Task.FromResult(new ToolOutput($"Added {kind} evidence {target} to {card.Id} \"{BoardScope.OneLine(card.Title)}\"."));
	}
}

internal sealed class CardWorkTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_work";
	public string Name => ToolName;
	public string Description =>
		"Associate one piece of work with a card, or detach it. kind is task, session, agent, commit, pr or url; target is " +
		"the task number, session or agent id, commit sha, pull request number or URL, and title is a few words on it. " +
		"Attaching the same kind and target twice is a no-op that still succeeds; detach removes only the matching item and " +
		"never touches the task. When a task that a card names is marked done with a passing check, Marten records that as " +
		"test evidence by itself. Association changes no execution: a card never starts, stops, messages or spends on an agent.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("kind", Schema.Enum("What kind of work it is.", BoardWorkKinds.Task, BoardWorkKinds.Session, BoardWorkKinds.Agent,
			BoardWorkKinds.Commit, BoardWorkKinds.Pr, BoardWorkKinds.Url)),
		("target", Schema.Str("The work itself: a task number, session or agent id, commit sha, pull request number or URL.")),
		("title", Schema.Str("A few words on what it is. Null for none.", nullable: true)),
		("detach", BoardScope.NullableFlag("True to remove the matching item; null or false to attach it.")));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var cardId = args.ReqString("cardId").Trim();
		var rawKind = args.ReqString("kind");
		var kind = BoardWorkKinds.Normalize(rawKind)
			?? throw new ToolException($"Unknown work kind \"{rawKind.Trim()}\": use {BoardWorkKinds.List}.");
		var target = Target(args.ReqString("target")) ?? throw new ToolException(
			"Work needs a target: a task number, session or agent id, commit sha, pull request number or URL.");
		if(kind == BoardWorkKinds.Agent && SelfReference(call.Agent, target) is { } self)
			throw new ToolException($"You can't attach {self} as work on a card: name the other agent whose work it is, or attach your task.");
		var work = new WorkAttach { Kind = kind, Target = target, Title = args.OptString("title") };
		var projectId = call.Project.Info.Id;
		if(BoardScope.Flag(args, "detach") ?? false) {
			var (card, removed) = call.Store.DetachWork(projectId, cardId, work, call.Agent);
			var items = Count(card.Work.Count, "work item");
			return Task.FromResult(new ToolOutput(removed
				? $"Detached {kind} {target} from {card.Id} \"{BoardScope.OneLine(card.Title)}\" ({items}). Detaching changes no task."
				: $"{card.Id} has no {kind} {target} work item; nothing changed ({items})."));
		}
		var (attached, added) = call.Store.AttachWork(projectId, cardId, work, call.Agent);
		var count = Count(attached.Work.Count, "work item");
		return Task.FromResult(new ToolOutput(added
			? $"Attached {kind} {target} to {attached.Id} \"{BoardScope.OneLine(attached.Title)}\" ({count})."
			: $"{attached.Id} already lists {kind} {target}; nothing changed ({count})."));
	}

	/// <summary>A target with surrounding space gone and a leading # off a number, so "#12" and "12" are one item.</summary>
	static string? Target(string? target) {
		var text = (target ?? "").Trim();
		if(text.Length == 0) return null;
		if(text[0] == '#' && text.Length > 1 && text[1..].All(char.IsAsciiDigit)) text = text[1..];
		return text;
	}

	/// <summary>How the target names the caller, when it does: its agent id or its name, so a card can't cite itself.</summary>
	static string? SelfReference(Agent agent, string target) =>
		string.Equals(target, agent.Info.Id, StringComparison.OrdinalIgnoreCase) || string.Equals(target, agent.Info.Name, StringComparison.OrdinalIgnoreCase)
			? $"{agent.Info.Name} ({agent.Info.Id})"
			: null;

	static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";
}

internal sealed class CardReplyTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_reply";
	public string Name => ToolName;
	public string Description =>
		"Reply on a card's conversation thread as yourself. Sera writes on a card from its UI and this is how the conversation " +
		"continues: the thread is the record of that conversation, not your transcript. One message, trimmed, at most 8 KiB, " +
		"about that card. Replying changes no board state and bumps no version; put outcomes in progress and acceptance criteria.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("text", Schema.Str("The message: what you want Sera or the next reader to know. Empty is refused.")));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var cardId = args.ReqString("cardId").Trim();
		var message = call.Store.Reply(call.Project.Info.Id, cardId, BoardScope.Actor(call.Agent), args.ReqString("text"));
		manager().Publish(new { type = "card-message", projectId = call.Project.Info.Id, cardId, seq = message.Seq });
		return Task.FromResult(new ToolOutput($"Replied on {cardId} as message #{message.Seq}."));
	}
}

internal sealed class CardDecideTool(Func<AgentManager> manager) : ITool {
	public const string ToolName = "card_decide";
	public string Name => ToolName;
	public string Description =>
		"Open a decision on a card: a question for a human, 2 to 6 options, your recommendation and whether it blocks the " +
		"card. Use it for a choice only a person can make, not for status. The decision stays on the card until a human answers; " +
		"carry on with other work rather than polling.";
	public JsonObject Parameters => Schema.Object(
		("project", Schema.Str("Project id or name. Null for your own; only your own project's board is reachable.", nullable: true)),
		("cardId", Schema.Str("Card id, e.g. c-1a2b3c4d.")),
		("question", Schema.Str("The question, short and specific.")),
		("options", BoardScope.StringList("2 to 6 choices, a few words each; put the one you recommend first.", "A choice.")),
		("recommendation", Schema.Str("Which option you recommend and why, in a line. Null for none.", nullable: true)),
		("blocking", BoardScope.NullableFlag("True when the card can't go on until a human answers. Null means not blocking.")));

	public Task<ToolOutput> InvokeAsync(IToolContext ctx, JsonObject args, CancellationToken ct) {
		var call = BoardScope.Open(manager, ctx, args);
		var options = BoardScope.Strings(args, "options");
		if(options is not { Count: >= 2 and <= 6 }) throw new ToolException("Give 2 to 6 options.");
		var question = args.ReqString("question").Trim();
		if(question.Length == 0) throw new ToolException("A decision needs a question.");
		var card = call.Store.Decide(call.Project.Info.Id, args.ReqString("cardId").Trim(), question, options,
			args.OptString("recommendation"), BoardScope.Flag(args, "blocking") ?? false, call.Agent);
		return Task.FromResult(new ToolOutput($"Opened a decision on {card.Id} \"{BoardScope.OneLine(card.Title)}\": {BoardScope.Clip(BoardScope.OneLine(question), 200)}. It waits for a human answer."));
	}
}
