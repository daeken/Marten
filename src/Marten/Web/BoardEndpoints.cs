using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Marten.Agents;
using Marten.Board;
using Marten.Storage;
using Marten.Tools;

namespace Marten.Web;

/// <summary>The board routes in docs/kanban.md. Operator/paired only; every mutation publishes one event.</summary>
internal static class BoardEndpoints {
	const string Actor = "Sera";
	const int CardHistory = 50;

	internal static void MapBoard(this RouteGroupBuilder api, AgentManager manager) {
		var routes = api.MapGroup("/projects/{projectId}/board");
		routes.AddEndpointFilter(async (context, next) => {
			context.HttpContext.Response.Headers.CacheControl = "no-store";
			return await next(context);
		});

		routes.MapGet("", (string projectId, bool? includeArchived, string? column, string? label) => Run(() =>
			Results.Ok(BoardPayload(Store(manager).Read(projectId, includeArchived ?? false), column, label, includeArchived ?? false)))).AllowPaired();

		routes.MapGet("/cards/{cardId}", (string projectId, string cardId) => Run(() => {
			var store = Store(manager);
			if(store.Card(projectId, cardId) is not { } card) return Results.NotFound();
			// The full card carries its own recent history, as the contract's "full card + history".
			var node = JsonSerializer.SerializeToNode(store.WithLiveWork(card), JsonIO.Options)!.AsObject();
			var page = store.History(projectId, cardId, CardHistory, null);
			node["history"] = JsonSerializer.SerializeToNode(page.Entries.Select(HistoryItem).ToList(), JsonIO.Options);
			return Results.Json(node);
		})).AllowPaired();

		routes.MapPost("/cards", (string projectId, CardCreate create) => Run(() => {
			var store = Store(manager);
			var card = store.CreateCard(projectId, create, Actor);
			Publish(manager, store, projectId);
			return Results.Created($"/api/projects/{projectId}/board/cards/{card.Id}", store.WithLiveWork(card));
		})).AllowPaired();

		routes.MapPatch("/cards/{cardId}", (string projectId, string cardId, JsonObject body) => Run(() => {
			var store = Store(manager);
			var before = store.Version(projectId);
			var card = store.PatchCard(projectId, cardId, ParsePatch(body), ExpectedVersion(body),
				ExpectedUpdatedAt(body), Actor);
			PublishIfChanged(manager, store, projectId, before);
			return Card(store, card);
		})).AllowPaired();

		routes.MapPost("/cards/{cardId}/move", (string projectId, string cardId, CardMove move) => Run(() => {
			if(string.IsNullOrWhiteSpace(move.ColumnId)) throw new BoardRequestException("A move needs a columnId.");
			var store = Store(manager);
			var before = store.Version(projectId);
			var card = store.MoveCard(projectId, cardId, move, move.ExpectedVersion, Actor);
			PublishIfChanged(manager, store, projectId, before);
			return Card(store, card);
		})).AllowPaired();

		routes.MapPost("/cards/{cardId}/archive", (string projectId, string cardId, CardArchive? body) => Run(() => {
			var store = Store(manager);
			var before = store.Version(projectId);
			var card = store.SetArchived(projectId, cardId, body?.Archived ?? true, Actor);
			PublishIfChanged(manager, store, projectId, before);
			return Card(store, card);
		})).AllowPaired();

		routes.MapPost("/cards/{cardId}/evidence", (string projectId, string cardId, EvidenceAdd add) => Run(() => {
			var store = Store(manager);
			var card = store.AddEvidence(projectId, cardId, add, Actor);
			Publish(manager, store, projectId);
			return Card(store, card);
		})).AllowPaired();

		// One route for both shapes: phase 2b's kind and target (with detach), and the phase 1 agent, task and note.
		// A no-op attach or detach changes nothing, so it publishes no event.
		routes.MapPost("/cards/{cardId}/work", (string projectId, string cardId, WorkPost post) => Run(() => {
			var store = Store(manager);
			var before = store.Version(projectId);
			var work = new WorkAttach { Kind = post.Kind ?? "", Target = post.Target ?? "", Title = post.Title };
			if(post.Detach == true) {
				if(string.IsNullOrWhiteSpace(work.Kind) || string.IsNullOrWhiteSpace(work.Target))
					throw new BoardRequestException("Detaching work needs the kind and target of the item to remove.");
				var (detached, _) = store.DetachWork(projectId, cardId, work, Actor);
				PublishIfChanged(manager, store, projectId, before);
				return Card(store, detached);
			}
			if(!string.IsNullOrWhiteSpace(work.Kind) || !string.IsNullOrWhiteSpace(work.Target)) {
				// agentId is optional here and names the owner of a task item; the tool always sends the caller.
				var (attached, _) = store.AttachWork(projectId, cardId, work, post.AgentId ?? "", Actor);
				PublishIfChanged(manager, store, projectId, before);
				return Card(store, attached);
			}
			if(!string.IsNullOrWhiteSpace(post.AgentId)) {
				var card = store.AddWork(projectId, cardId, new WorkAdd { AgentId = post.AgentId, Task = post.Task, Note = post.Note }, Actor);
				Publish(manager, store, projectId);
				return Card(store, card);
			}
			throw new BoardRequestException("A work item needs a kind and a target; the phase 1 agentId, task and note still attach.");
		})).AllowPaired();

		routes.MapPost("/cards/{cardId}/decisions", (string projectId, string cardId, DecisionAsk ask) => Run(() => {
			var store = Store(manager);
			var card = store.AskDecision(projectId, cardId, ask, Actor);
			Publish(manager, store, projectId);
			return Card(store, card);
		})).AllowPaired();

		// The card mutation is the record; the event and the wake only tell the project's orchestrator to act on it.
		routes.MapPost("/cards/{cardId}/decisions/{decisionId}/answer", (string projectId, string cardId, string decisionId, DecisionAnswerInput answer) => Run(() => {
			var store = Store(manager);
			var card = store.AnswerDecision(projectId, cardId, decisionId, answer, Actor);
			Publish(manager, store, projectId);
			Answered(manager, projectId, card, decisionId);
			return Card(store, card);
		})).AllowPaired();

		// ---- Card conversations ----

		// No cursor is the newest page; after catches up live and before pages backwards. The UI appends from the event
		// and fetches the window it needs, so the event carries only the seq.
		routes.MapGet("/cards/{cardId}/messages", (string projectId, string cardId, int? after, int? limit, int? before) => Run(() => {
			var page = Store(manager).Messages(projectId, cardId, after, limit, before);
			return Results.Ok(new { messages = page.Messages, lastSeq = page.LastSeq, page.HasOlder });
		})).AllowPaired();

		// The appended message is the record; waking the orchestrator is best effort and never fails the request.
		routes.MapPost("/cards/{cardId}/messages", (string projectId, string cardId, ThreadPost? body) => Run(() => {
			var store = Store(manager);
			var message = store.Append(projectId, cardId, ThreadRoles.Sera, Actor, body?.Text);
			manager.Publish(new { type = "card-message", projectId, cardId, seq = message.Seq });
			Wake(manager, store, projectId, cardId);
			return Results.Ok(message);
		})).AllowPaired();

		routes.MapGet("/history", (string projectId, string? card, int? limit, int? before) => Run(() => {
			var page = Store(manager).History(projectId, card, limit ?? 50, before);
			return Results.Ok(new { entries = page.Entries.Select(HistoryItem).ToList(), page.HasOlder });
		})).AllowPaired();

		routes.MapPost("/columns", (string projectId, ColumnCreate create, bool? includeArchived) => Run(() => {
			var store = Store(manager);
			var board = store.AddColumn(projectId, create, Actor);
			Publish(manager, store, projectId);
			return Results.Ok(BoardPayload(board, includeArchived: includeArchived ?? false));
		})).AllowPaired();

		routes.MapPatch("/columns/{columnId}", (string projectId, string columnId, JsonObject body, bool? includeArchived) => Run(() => {
			var store = Store(manager);
			var before = store.Version(projectId);
			var board = store.PatchColumn(projectId, columnId, ParseColumnPatch(body), Actor, ExpectedVersion(body));
			PublishIfChanged(manager, store, projectId, before);
			return Results.Ok(BoardPayload(board, includeArchived: includeArchived ?? false));
		})).AllowPaired();

		routes.MapPost("/columns/{columnId}/move", (string projectId, string columnId, ColumnMove move, bool? includeArchived) => Run(() => {
			if(move.Position is not int position) throw new BoardRequestException("A column move needs a position.");
			var store = Store(manager);
			var before = store.Version(projectId);
			var board = store.MoveColumn(projectId, columnId, position, Actor, move.ExpectedVersion);
			PublishIfChanged(manager, store, projectId, before);
			return Results.Ok(BoardPayload(board, includeArchived: includeArchived ?? false));
		})).AllowPaired();

		// DELETE does not infer a body parameter, so the optional body is read inside the guarded path.
		routes.MapDelete("/columns/{columnId}", (HttpContext ctx, string projectId, string columnId, bool? includeArchived) => Run(async () => {
			var body = await ReadOptional<ColumnDelete>(ctx);
			var store = Store(manager);
			var board = store.DeleteColumn(projectId, columnId, body?.TargetColumnId, Actor, body?.ExpectedVersion);
			Publish(manager, store, projectId);
			return Results.Ok(BoardPayload(board, includeArchived: includeArchived ?? false));
		})).AllowPaired();
	}

	// ---- Helpers ----

	/// <summary>A DELETE may carry a small JSON body; an empty body means the defaults.</summary>
	static async Task<T?> ReadOptional<T>(HttpContext ctx) where T : class {
		// The cap applies to the bytes actually read, so a chunked body without a length cannot slip past.
		var buffer = new byte[BodyLimit + 1];
		var total = 0;
		while(total < buffer.Length) {
			var read = await ctx.Request.Body.ReadAsync(buffer.AsMemory(total), ctx.RequestAborted);
			if(read <= 0) break;
			total += read;
		}
		if(total > BodyLimit) throw new BoardRequestException("The body is too large for this route.");
		var text = System.Text.Encoding.UTF8.GetString(buffer, 0, total);
		if(string.IsNullOrWhiteSpace(text)) return null;
		try { return JsonSerializer.Deserialize<T>(text, JsonIO.Options); }
		catch(JsonException) { throw new BoardRequestException("The body is not valid JSON for this route."); }
	}

	const int BodyLimit = 64 * 1024;

	static BoardStore Store(AgentManager manager) =>
		manager.Boards ?? throw new InvalidOperationException("The board store is not configured.");

	static IResult Run(Func<IResult> action) {
		try { return action(); }
		catch(BoardException e) when(e is not BoardStorageException) { return Fail(e); }
	}

	/// <summary>The same guards for handlers that read the request body, where the read itself can fail.</summary>
	static async Task<IResult> Run(Func<Task<IResult>> action) {
		try { return await action(); }
		catch(BoardException e) when(e is not BoardStorageException) { return Fail(e); }
	}

	static IResult Fail(BoardException e) => e switch {
		BoardNotFoundException => Results.Problem(e.Message, statusCode: StatusCodes.Status404NotFound),
		BoardReferenceException => Results.Problem(e.Message, statusCode: StatusCodes.Status422UnprocessableEntity),
		BoardRequestException => Results.Problem(e.Message, statusCode: StatusCodes.Status400BadRequest),
		BoardVersionConflict conflict => Results.Json(new { error = "board-version", version = conflict.Version }, statusCode: StatusCodes.Status409Conflict),
		_ => throw e,
	};

	/// <summary>How many earlier messages a wake quotes, and how much of each.</summary>
	const int WakeMessages = 3, WakeChars = 400;

	/// <summary>
	/// Tell the project's orchestrator that Sera wrote on a card: one queued message naming the card, its column,
	/// its acceptance counts and the last few messages. A missing, paused or closed orchestrator is not an error:
	/// the appended message stays the record, and the next read or answer sees it.
	/// </summary>
	static void Wake(AgentManager manager, BoardStore store, string projectId, string cardId) {
		try {
			Wake(manager, projectId, WakeText(store, projectId, cardId), "card-message");
		} catch(BoardException) {
			// Chat must not fail because the board's files could not be read for the wake.
		}
	}

	/// <summary>
	/// One event and one queued message per answered decision, so the project's orchestrator can act without polling.
	/// The answer is already written and versioned: neither half of this can fail it.
	/// </summary>
	static void Answered(AgentManager manager, string projectId, BoardCard card, string decisionId) {
		manager.Publish(new { type = "decision-answered", projectId, cardId = card.Id, decisionId });
		if(card.Decisions.FirstOrDefault(d => d.Id == decisionId) is not { } decision) return;
		try {
			Wake(manager, projectId, AnsweredText(card, decision), "decision-answered");
		} catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) {
			// The answer is written and versioned; a message that cannot be queued must not turn it into an error.
			Console.Error.WriteLine($"Unable to wake {projectId}'s orchestrator about answered decision {decisionId} ({e.GetType().Name}).");
		}
	}

	/// <summary>Names the card, the question and what was chosen; the answer itself already names who answered.</summary>
	static string AnsweredText(BoardCard card, DecisionItem decision) {
		var text = new StringBuilder();
		text.Append($"Sera answered a decision on card {card.Id} \"{BoardScope.OneLine(card.Title)}\": ");
		text.Append($"{BoardScope.OneLine(decision.Question)}\n");
		text.Append($"Chosen: {BoardScope.OneLine(decision.Answer) ?? ""}");
		if(decision.Blocking) text.Append(" (blocking)");
		text.Append("\nThe answer is on the card and its board version moved; no reply is needed for the record. ");
		text.Append("Act on the answer — update the card, the plan or a task agent's brief — and use card_reply if Sera should hear the outcome.");
		return text.ToString();
	}

	/// <summary>
	/// Queue one message to the project's orchestrator. A project with no orchestrator, or one that is closed, is not an
	/// error: the card is the record either way, and a paused orchestrator simply holds the message until it runs.
	/// </summary>
	static void Wake(AgentManager manager, string projectId, string text, string reason) {
		if(manager.GetProject(projectId)?.Info.OrchestratorId is not { } orchestratorId || manager.Get(orchestratorId) is not { } orchestrator) return;
		// A closed orchestrator stays closed rather than being reopened by a card.
		if(orchestrator.Info.Closed) return;
		orchestrator.Send(new Inbound("Sera", text, SendMode.Queued, reason));
	}

	static string WakeText(BoardStore store, string projectId, string cardId) {
		var board = store.Read(projectId, includeArchived: true);
		var card = board.Cards.FirstOrDefault(c => c.Id == cardId) ?? throw new BoardNotFoundException($"Unknown card {cardId}.");
		var column = board.Columns.FirstOrDefault(c => c.Id == card.ColumnId)?.Title ?? card.ColumnId;
		var met = card.Acceptance.Count(a => string.Equals(a.State, BoardStates.Met, StringComparison.OrdinalIgnoreCase));
		var text = new StringBuilder();
		text.Append($"Sera wrote on card {card.Id} \"{BoardScope.OneLine(card.Title)}\" in {column}");
		if(card.Acceptance.Count > 0) text.Append($" ({met}/{card.Acceptance.Count} acceptance met)");
		if(card.Archived) text.Append(" (archived)");
		text.Append(":\n");
		foreach(var message in store.Messages(projectId, cardId, null, WakeMessages).Messages)
			text.Append($"- {message.Author}: {BoardScope.Clip(BoardScope.OneLine(message.Text), WakeChars)}\n");
		text.Append($"Reply on the card with card_reply (cardId {card.Id}, text …): that thread is the conversation of record, so keep it about this card. ");
		text.Append("Delegate by spawning a task agent with the card as its brief if that is the right shape.");
		return text.ToString();
	}

	static void Publish(AgentManager manager, BoardStore store, string projectId) =>
		manager.Publish(new { type = "board", projectId, version = store.Version(projectId) });

	/// <summary>A no-op patch is not a mutation, so it does not wake every open board.</summary>
	static void PublishIfChanged(AgentManager manager, BoardStore store, string projectId, int before) {
		var version = store.Version(projectId);
		if(version != before) manager.Publish(new { type = "board", projectId, version });
	}

	/// <summary>Every board payload: columns in display order and ordered card summaries, archived cards excluded unless asked.</summary>
	static object BoardPayload(BoardSnapshot board, string? column = null, string? label = null, bool includeArchived = false) {
		var order = board.Columns.Select((c, i) => (c.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
		var cards = board.Cards
			.Where(c => includeArchived || !c.Archived)
			.Where(c => string.IsNullOrEmpty(column) || c.ColumnId == column)
			.Where(c => string.IsNullOrEmpty(label) || c.Labels.Contains(label, StringComparer.Ordinal))
			.OrderBy(c => order.GetValueOrDefault(c.ColumnId, int.MaxValue))
			.ThenBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal)
			.Select(Summary).ToList();
		return new { board.Version, board.Columns, cards };
	}

	/// <summary>
	/// A full card as the board serves it: work items carry the title of the task they name and the live status of the
	/// agent they name, both resolved on the way out and neither stored.
	/// </summary>
	static IResult Card(BoardStore store, BoardCard card) => Results.Ok(store.WithLiveWork(card));

	static object Summary(BoardCard card) => new {
		card.Id, card.ColumnId, card.Position, card.Title, card.Priority, card.Labels,
		acceptance = new { total = card.Acceptance.Count, met = card.Acceptance.Count(a => a.State == BoardStates.Met) },
		card.Archived, card.UpdatedAt, card.Progress,
		blockingDecisions = card.Decisions.Count(d => d.Blocking && d.State == BoardStates.Open),
		dependencies = card.Dependencies.Select(d => d.CardId).ToArray(),
		card.ParentId,
	};

	static object HistoryItem(BoardHistoryItem item) => new {
		item.Seq, item.Entry.At, item.Entry.Actor, item.Entry.Action, item.Entry.CardId,
		item.Entry.Summary, item.Entry.Reason, item.Entry.Version,
	};

	static CardPatch ParsePatch(JsonObject body) => Parse(body, () => new CardPatch {
		Title = Text(body, "title"),
		ColumnId = Text(body, "columnId"),
		Description = Text(body, "description"),
		Spec = Text(body, "spec"),
		Progress = Text(body, "progress"),
		Reason = Text(body, "reason"),
		Acceptance = Items<AcceptanceItem>(body, "acceptance"),
		Priority = Number(body, "priority"),
		Labels = Items<string>(body, "labels"),
		Links = Items<BoardLink>(body, "links"),
		Dependencies = Items<CardDependency>(body, "dependencies"),
		ParentId = Text(body, "parentId"),
		Budget = Object<Budget>(body, "budget"),
		Archived = Flag(body, "archived"),
	});

	static ColumnPatch ParseColumnPatch(JsonObject body) => Parse(body, () => new ColumnPatch {
		Title = Text(body, "title"),
		Role = Text(body, "role"),
		Position = Integer(body, "position"),
	});

	static T Parse<T>(JsonObject body, Func<T> parse) {
		try { return parse(); }
		catch(Exception e) when(e is JsonException or InvalidOperationException or NotSupportedException or FormatException) {
			throw new BoardRequestException("A field in the body has the wrong type.");
		}
	}

	static Optional<string> Text(JsonObject body, string name) =>
		!body.TryGetPropertyValue(name, out var node) ? default
			: Optional<string>.Of(node is null ? null : node.Deserialize<string>(JsonIO.Options));

	static Optional<int?> Number(JsonObject body, string name) =>
		!body.TryGetPropertyValue(name, out var node) ? default
			: Optional<int?>.Of(node is null ? null : node.Deserialize<int>(JsonIO.Options));

	static Optional<int> Integer(JsonObject body, string name) =>
		!body.TryGetPropertyValue(name, out var node) || node is null ? default
			: Optional<int>.Of(node.Deserialize<int>(JsonIO.Options));

	static Optional<bool> Flag(JsonObject body, string name) =>
		!body.TryGetPropertyValue(name, out var node) || node is null ? default
			: Optional<bool>.Of(node.Deserialize<bool>(JsonIO.Options));

	static Optional<List<T>> Items<T>(JsonObject body, string name) =>
		!body.TryGetPropertyValue(name, out var node) ? default
			: Optional<List<T>>.Of(node is null ? null : node.Deserialize<List<T>>(JsonIO.Options));

	static Optional<T> Object<T>(JsonObject body, string name) where T : class =>
		!body.TryGetPropertyValue(name, out var node) ? default
			: Optional<T>.Of(node is null ? null : node.Deserialize<T>(JsonIO.Options));

	static int? ExpectedVersion(JsonObject body) =>
		body.TryGetPropertyValue("expectedVersion", out var node) && node is not null
			? Parse(body, () => node.Deserialize<int>(JsonIO.Options)) : null;

	static DateTimeOffset? ExpectedUpdatedAt(JsonObject body) =>
		body.TryGetPropertyValue("expectedUpdatedAt", out var node) && node is not null
			? Parse(body, () => node.Deserialize<DateTimeOffset>(JsonIO.Options)) : null;
}
