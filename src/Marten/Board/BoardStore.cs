using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Marten.Agents;
using Marten.Projects;
using Marten.Storage;

namespace Marten.Board;

/// <summary>
/// The only writer of a project's board/board.json and board/history.jsonl. One lock per project
/// serialises mutations; readers rely on the atomic replace, and history is append-only.
/// Card conversations live beside them under board/cards/ (see CardThread.cs) and share the lock.
/// </summary>
public sealed partial class BoardStore(Func<AgentManager> manager) {
	const int HistoryMax = 500;
	const int HistoryDefault = 50;
	static readonly ConcurrentDictionary<string, object> gates = new(StringComparer.Ordinal);

	public BoardSnapshot Read(string projectId, bool includeArchived = false) {
		var board = Load(RequireProject(projectId));
		return includeArchived ? board : board with { Cards = board.Cards.Where(c => !c.Archived).ToList() };
	}

	public BoardCard? Card(string projectId, string cardId) =>
		Load(RequireProject(projectId)).Cards.FirstOrDefault(c => c.Id == cardId);

	/// <summary>
	/// The card as a reader should see it: every work item naming a task carries that task's title, looked up on the
	/// agent that owns it, and every item naming an agent carries that agent's live status. The copy is for the response
	/// only, so the stored item keeps its shape; an unknown agent, a closed one, or a task that no longer exists leaves
	/// the item with no title or no status, and it still reads by its number.
	/// </summary>
	public BoardCard WithLiveWork(BoardCard card) {
		if(card.Work.Count == 0) return card;
		var changed = false;
		var work = new List<WorkItem>(card.Work.Count);
		foreach(var item in card.Work) {
			var title = BoardWorkKinds.NamedTask(item) is { } taskId && manager().Get(item.AgentId)?.GetTask(taskId)?.Title is { Length: > 0 } known
				? known : null;
			var status = LiveAgentStatus(item.AgentId);
			if(!string.Equals(title, item.TaskTitle, StringComparison.Ordinal) || !Equals(status, item.AgentStatus)) changed = true;
			work.Add(item with { TaskTitle = title, AgentStatus = status });
		}
		return changed ? card with { Work = work } : card;
	}

	/// <summary>
	/// The agent a work item names as it is now: its status, its status line and the first open task on its list, which is
	/// the one it is on. An item naming no agent, or one that is unknown or closed, has none. Nothing is written.
	/// </summary>
	AgentStatusView? LiveAgentStatus(string? agentId) {
		if(string.IsNullOrWhiteSpace(agentId) || manager().Get(agentId) is not { } agent || agent.Info.Closed) return null;
		var task = agent.Tasks.FirstOrDefault(t => t.State == TaskState.Open);
		return new AgentStatusView {
			Status = agent.Status,
			Detail = agent.StatusDetail,
			Task = task?.Title is { Length: > 0 } title ? title : null,
		};
	}

	/// <summary>The board's current version; also the cheapest way to learn that a project exists.</summary>
	public int Version(string projectId) => Load(RequireProject(projectId)).Version;

	// ---- Cards ----

	public BoardCard CreateCard(string projectId, CardCreate create, string actor) => Mutate(projectId, board => {
		var title = Clean(create.Title) ?? throw new BoardRequestException("A card needs a non-empty title.");
		var columnId = Clean(create.ColumnId) ?? board.Columns.FirstOrDefault()?.Id
			?? throw new BoardRequestException("The board has no columns.");
		var column = board.Columns.FirstOrDefault(c => c.Id == columnId) ?? throw new BoardReferenceException($"Unknown column {columnId}.");
		if(Clean(create.ParentId) is { } parentId) {
			RequireCard(board, parentId, "parent");
		}
		var now = DateTimeOffset.UtcNow;
		var card = new BoardCard {
			Id = NewId(board.Cards.Select(c => c.Id), "c-"),
			ColumnId = column.Id,
			Title = title,
			Description = Clean(create.Description),
			Spec = Clean(create.Spec),
			Acceptance = NormalizeAcceptance(create.Acceptance),
			Priority = create.Priority,
			Labels = NormalizeLabels(create.Labels),
			Links = NormalizeLinks(create.Links),
			ParentId = Clean(create.ParentId),
			CreatedAt = now,
			CreatedBy = actor,
			UpdatedAt = now,
			UpdatedBy = actor,
		};
		// Sparse append, renumbering the column if its window is exhausted.
		var ordered = board.Cards.Where(c => c.ColumnId == column.Id)
			.OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
		ordered.Add(card);
		Place(ordered, ordered.Count - 1, null);
		card = ordered[^1];
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.CardCreate, CardId = card.Id,
			Summary = $"Created \"{card.Title}\" in {column.Title}.",
		};
		var cards = board.Cards.Where(c => c.ColumnId != column.Id).Concat(ordered).ToList();
		return new Applied<BoardCard>(board with { Cards = cards }, history, card);
	});

	public BoardCard PatchCard(string projectId, string cardId, CardPatch patch, int? expectedVersion, DateTimeOffset? expectedUpdatedAt, string actor) =>
		Mutate(projectId, board => {
			CheckVersion(board, expectedVersion);
			var index = board.Cards.FindIndex(c => c.Id == cardId);
			if(index < 0) throw new BoardNotFoundException($"Unknown card {cardId}.");
			var card = board.Cards[index];
			if(expectedUpdatedAt is { } at && card.UpdatedAt != at)
				throw new BoardVersionConflict("That card changed since you read it.", board.Version);
			var changed = new List<string>();
			if(patch.Title.Set) {
				var title = Clean(patch.Title.Value) ?? throw new BoardRequestException("A card needs a non-empty title.");
				if(title != card.Title) { card = card with { Title = title }; changed.Add("title"); }
			}
			if(patch.Description.Set && Clean(patch.Description.Value) != card.Description) {
				card = card with { Description = Clean(patch.Description.Value) }; changed.Add("description");
			}
			if(patch.Spec.Set && Clean(patch.Spec.Value) != card.Spec) {
				card = card with { Spec = Clean(patch.Spec.Value) }; changed.Add("spec");
			}
			if(patch.Progress.Set && Clean(patch.Progress.Value) != card.Progress) {
				card = card with { Progress = Clean(patch.Progress.Value) }; changed.Add("progress");
			}
			if(patch.Acceptance.Set) {
				var acceptance = NormalizeAcceptance(patch.Acceptance.Value);
				if(!Same(acceptance, card.Acceptance)) { card = card with { Acceptance = acceptance }; changed.Add("acceptance"); }
			}
			if(patch.Priority.Set && patch.Priority.Value != card.Priority) {
				card = card with { Priority = patch.Priority.Value }; changed.Add("priority");
			}
			if(patch.Labels.Set) {
				var labels = NormalizeLabels(patch.Labels.Value);
				if(!Same(labels, card.Labels)) { card = card with { Labels = labels }; changed.Add("labels"); }
			}
			if(patch.Links.Set) {
				var links = NormalizeLinks(patch.Links.Value);
				if(!Same(links, card.Links)) { card = card with { Links = links }; changed.Add("links"); }
			}
			if(patch.Dependencies.Set) {
				var dependencies = NormalizeDependencies(board, card.Id, patch.Dependencies.Value);
				if(!Same(dependencies, card.Dependencies)) { card = card with { Dependencies = dependencies }; changed.Add("dependencies"); }
			}
			if(patch.ParentId.Set) {
				var parent = Clean(patch.ParentId.Value);
				if(parent != null) {
					if(parent == card.Id) throw new BoardReferenceException("A card cannot be its own parent.");
					RequireCard(board, parent, "parent");
				}
				if(parent != card.ParentId) { card = card with { ParentId = parent }; changed.Add("parent"); }
			}
			if(patch.Budget.Set && patch.Budget.Value?.MaxUsd != card.Budget?.MaxUsd) {
				card = card with { Budget = patch.Budget.Value }; changed.Add("budget");
			}
			string? moveTo = null;
			if(patch.ColumnId.Set) {
				var target = Clean(patch.ColumnId.Value) ?? throw new BoardRequestException("A card needs a column.");
				if(board.Columns.All(c => c.Id != target)) throw new BoardReferenceException($"Unknown column {target}.");
				if(target != card.ColumnId) { card = card with { ColumnId = target }; moveTo = target; changed.Add("column"); }
			}
			var archivedChanged = false;
			if(patch.Archived.Set && patch.Archived.Value != card.Archived) {
				card = card with { Archived = patch.Archived.Value };
				archivedChanged = true;
				changed.Add(card.Archived ? "archived" : "restored");
			}
			if(changed.Count == 0) return new Applied<BoardCard>(board, null, card);
			var now = DateTimeOffset.UtcNow;
			card = card with { UpdatedAt = now, UpdatedBy = actor };
			List<BoardCard> cards;
			if(moveTo != null) {
				// Appended after the target column's cards, the same place a create would land.
				var others = board.Cards.Where(c => c.Id != card.Id).ToList();
				var ordered = others.Where(c => c.ColumnId == moveTo).OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
				ordered.Add(card);
				Place(ordered, ordered.Count - 1, null);
				card = ordered[^1];
				cards = others.Where(c => c.ColumnId != moveTo).Concat(ordered).ToList();
			} else {
				cards = board.Cards.ToList();
				cards[index] = card;
			}
			var archiveOnly = archivedChanged && changed.Count == 1;
			var history = new BoardHistoryEntry {
				At = now, Actor = actor, CardId = card.Id,
				Action = archiveOnly ? (card.Archived ? BoardActions.CardArchive : BoardActions.CardRestore) : BoardActions.CardUpdate,
				Summary = archiveOnly
					? (card.Archived ? $"Archived \"{card.Title}\"." : $"Restored \"{card.Title}\".")
					: $"Updated {string.Join(", ", changed)} on \"{card.Title}\".",
				Reason = Clean(patch.Reason.Value),
			};
			return new Applied<BoardCard>(board with { Cards = cards }, history, card);
		});

	public BoardCard MoveCard(string projectId, string cardId, string columnId, int? position, int? expectedVersion, string actor) =>
		MoveCard(projectId, cardId, new CardMove { ColumnId = columnId, Position = position }, expectedVersion, actor);

	/// <summary>before/after name cards in the destination column; the card lands before or after them.</summary>
	internal BoardCard MoveCard(string projectId, string cardId, CardMove move, int? expectedVersion, string actor) =>
		Mutate(projectId, board => {
			CheckVersion(board, expectedVersion);
			var card = board.Cards.FirstOrDefault(c => c.Id == cardId) ?? throw new BoardNotFoundException($"Unknown card {cardId}.");
			var column = board.Columns.FirstOrDefault(c => c.Id == Clean(move.ColumnId))
				?? throw new BoardReferenceException($"Unknown column {move.ColumnId}.");
			var target = board.Cards
				.Where(c => c.ColumnId == column.Id && c.Id != cardId)
				.OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
			int index;
			if(move.Position is int requested) index = IndexFor(target, requested);
			else if(Clean(move.Before) is { } before) {
				index = target.FindIndex(c => c.Id == before);
				if(index < 0) throw new BoardReferenceException($"Unknown card {before}.");
			} else if(Clean(move.After) is { } after) {
				var at = target.FindIndex(c => c.Id == after);
				if(at < 0) throw new BoardReferenceException($"Unknown card {after}.");
				index = at + 1;
			} else index = target.Count;
			var ordered = target.ToList();
			ordered.Insert(index, card);
			Place(ordered, index, move.Position);
			var now = DateTimeOffset.UtcNow;
			var moved = ordered[index] with { ColumnId = column.Id, UpdatedAt = now, UpdatedBy = actor };
			ordered[index] = moved;
			var cards = board.Cards.Where(c => c.Id != cardId && c.ColumnId != column.Id).Concat(ordered).ToList();
			var history = new BoardHistoryEntry {
				At = now, Actor = actor, Action = BoardActions.CardMove, CardId = card.Id,
				Summary = $"Moved \"{card.Title}\" to {column.Title}.",
			};
			return new Applied<BoardCard>(board with { Cards = cards }, history, moved);
		});

	public BoardCard SetArchived(string projectId, string cardId, bool archived, string actor) => Mutate(projectId, board => {
		var index = board.Cards.FindIndex(c => c.Id == cardId);
		if(index < 0) throw new BoardNotFoundException($"Unknown card {cardId}.");
		var card = board.Cards[index];
		if(card.Archived == archived) return new Applied<BoardCard>(board, null, card);
		var now = DateTimeOffset.UtcNow;
		card = card with { Archived = archived, UpdatedAt = now, UpdatedBy = actor };
		var cards = board.Cards.ToList();
		cards[index] = card;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = archived ? BoardActions.CardArchive : BoardActions.CardRestore, CardId = card.Id,
			Summary = archived ? $"Archived \"{card.Title}\"." : $"Restored \"{card.Title}\".",
		};
		return new Applied<BoardCard>(board with { Cards = cards }, history, card);
	});

	public BoardCard AddEvidence(string projectId, string cardId, EvidenceAdd add, string actor) => Mutate(projectId, board => {
		var kind = Clean(add.Kind) ?? throw new BoardRequestException("Evidence needs a kind.");
		var target = Clean(add.Target) ?? throw new BoardRequestException("Evidence needs a target.");
		var (index, card) = RequireCardIndex(board, cardId);
		var now = DateTimeOffset.UtcNow;
		var evidence = new EvidenceItem {
			Id = NextId(card.Evidence.Select(e => e.Id), "ev-"), Kind = kind, Target = target,
			Summary = Clean(add.Summary), At = now, By = actor,
		};
		card = card with { Evidence = [..card.Evidence, evidence], UpdatedAt = now, UpdatedBy = actor };
		var cards = board.Cards.ToList();
		cards[index] = card;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.EvidenceAdd, CardId = card.Id,
			Summary = $"Attached {kind} evidence {target} to \"{card.Title}\".",
		};
		return new Applied<BoardCard>(board with { Cards = cards }, history, card);
	});

	public BoardCard AddWork(string projectId, string cardId, WorkAdd add, string actor) => Mutate(projectId, board => {
		var agentId = Clean(add.AgentId) ?? throw new BoardRequestException("Work needs an agentId.");
		var (index, card) = RequireCardIndex(board, cardId);
		var now = DateTimeOffset.UtcNow;
		card = card with {
			Work = [..card.Work, new WorkItem { AgentId = agentId, Task = Clean(add.Task), Note = Clean(add.Note), At = now }],
			UpdatedAt = now, UpdatedBy = actor,
		};
		var cards = board.Cards.ToList();
		cards[index] = card;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.WorkAttach, CardId = card.Id,
			Summary = $"Associated work by {agentId} with \"{card.Title}\".",
		};
		return new Applied<BoardCard>(board with { Cards = cards }, history, card);
	});

	/// <summary>
	/// Attach one work item. The same kind and target twice is the same association, so it writes nothing and bumps
	/// no version; the card comes back either way with whether anything changed.
	/// </summary>
	public (BoardCard Card, bool Changed) AttachWork(string projectId, string cardId, WorkAttach add, string agentId, string actor) =>
		Mutate(projectId, board => {
			var kind = BoardWorkKinds.Normalize(add.Kind)
				?? throw new BoardRequestException($"Unknown work kind \"{add.Kind}\": use {BoardWorkKinds.List}.");
			var target = Clean(add.Target) ?? throw new BoardRequestException("Work needs a target.");
			var (index, card) = RequireCardIndex(board, cardId);
			if(card.Work.Any(work => BoardWorkKinds.Same(work, kind, target)))
				return new Applied<(BoardCard Card, bool Changed)>(board, null, (card, false));
			var now = DateTimeOffset.UtcNow;
			card = card with {
				Work = [..card.Work, new WorkItem {
					// A work item naming an agent is that agent's work; everything else is the work of whoever attached it.
					AgentId = kind == BoardWorkKinds.Agent ? target : Clean(agentId) ?? "",
					Task = kind == BoardWorkKinds.Task ? target : null,
					Kind = kind, Target = target, Title = Clean(add.Title), At = now,
				}],
				UpdatedAt = now, UpdatedBy = actor,
			};
			var cards = board.Cards.ToList();
			cards[index] = card;
			var history = new BoardHistoryEntry {
				At = now, Actor = actor, Action = BoardActions.WorkAttach, CardId = card.Id,
				Summary = $"Attached {kind} {target} to \"{card.Title}\".",
			};
			return new Applied<(BoardCard Card, bool Changed)>(board with { Cards = cards }, history, (card, true));
		});

	/// <summary>
	/// Detach the one item with this kind and target, leaving every other item alone. An item the card does not
	/// carry is not an error and changes nothing; detaching never touches the task the item named.
	/// </summary>
	public (BoardCard Card, bool Changed) DetachWork(string projectId, string cardId, WorkAttach work, string actor) =>
		Mutate(projectId, board => {
			var kind = BoardWorkKinds.Normalize(work.Kind)
				?? throw new BoardRequestException($"Unknown work kind \"{work.Kind}\": use {BoardWorkKinds.List}.");
			var target = Clean(work.Target) ?? throw new BoardRequestException("Work needs a target.");
			var (index, card) = RequireCardIndex(board, cardId);
			var at = card.Work.FindIndex(item => BoardWorkKinds.Same(item, kind, target));
			if(at < 0) {
				// Nothing to match on a phase 1 item, so say why rather than reporting a no-op that looks like success.
				if(kind == BoardWorkKinds.Task && card.Work.Any(item => string.IsNullOrEmpty(item.Kind) &&
					string.Equals((item.Task ?? "").Trim(), target, StringComparison.OrdinalIgnoreCase)))
					throw new BoardRequestException("That item was attached in the phase 1 shape (agent, task, note) and carries no kind and target, so it cannot be detached. Nothing changed.");
				return new Applied<(BoardCard Card, bool Changed)>(board, null, (card, false));
			}
			var items = card.Work.ToList();
			items.RemoveAt(at);
			var now = DateTimeOffset.UtcNow;
			card = card with { Work = items, UpdatedAt = now, UpdatedBy = actor };
			var cards = board.Cards.ToList();
			cards[index] = card;
			var history = new BoardHistoryEntry {
				At = now, Actor = actor, Action = BoardActions.WorkDetach, CardId = card.Id,
				Summary = $"Detached {kind} {target} from \"{card.Title}\".",
			};
			return new Applied<(BoardCard Card, bool Changed)>(board with { Cards = cards }, history, (card, true));
		});

	/// <summary>
	/// Append evidence unless an identical item is already on the card. Mechanical evidence from a passing completion
	/// check goes through here with <paramref name="automatic"/> set, so a repeated completion writes nothing, one new
	/// fact is one version bump, and a client can tell Marten's own evidence from a hand-added one.
	/// </summary>
	public bool AddEvidenceOnce(string projectId, string cardId, EvidenceAdd add, string actor, bool automatic = false) => Mutate(projectId, board => {
		var kind = Clean(add.Kind) ?? throw new BoardRequestException("Evidence needs a kind.");
		var target = Clean(add.Target) ?? throw new BoardRequestException("Evidence needs a target.");
		var summary = Clean(add.Summary);
		var (index, card) = RequireCardIndex(board, cardId);
		if(card.Evidence.Any(e => SameText(e.Kind, kind) && SameText(e.Target, target) && SameText(e.Summary, summary)))
			return new Applied<bool>(board, null, false);
		var now = DateTimeOffset.UtcNow;
		var evidence = new EvidenceItem {
			Id = NextId(card.Evidence.Select(e => e.Id), "ev-"), Kind = kind, Target = target, Summary = summary, At = now, By = actor,
			Automatic = automatic,
		};
		card = card with { Evidence = [..card.Evidence, evidence], UpdatedAt = now, UpdatedBy = actor };
		var cards = board.Cards.ToList();
		cards[index] = card;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.EvidenceAdd, CardId = card.Id,
			Summary = $"Attached {kind} evidence {target} to \"{card.Title}\".",
		};
		return new Applied<bool>(board with { Cards = cards }, history, true);
	});

	public BoardCard AskDecision(string projectId, string cardId, DecisionAsk ask, string actor) => Mutate(projectId, board => {
		var question = Clean(ask.Question) ?? throw new BoardRequestException("A decision needs a question.");
		var options = (ask.Options ?? []).Select(o => new DecisionOption {
			Label = Clean(o.Label) ?? throw new BoardRequestException("Every decision option needs a label."),
			Description = Clean(o.Description),
		}).ToList();
		if(options.Count == 0) throw new BoardRequestException("A decision needs at least one option.");
		var (index, card) = RequireCardIndex(board, cardId);
		var now = DateTimeOffset.UtcNow;
		var decision = new DecisionItem {
			Id = NextId(card.Decisions.Select(d => d.Id), "d-"), Question = question, Context = Clean(ask.Context),
			Options = options, Recommendation = Clean(ask.Recommendation), Blocking = ask.Blocking,
			State = BoardStates.Open, At = now,
		};
		card = card with { Decisions = [..card.Decisions, decision], UpdatedAt = now, UpdatedBy = actor };
		var cards = board.Cards.ToList();
		cards[index] = card;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.DecisionAsk, CardId = card.Id,
			Summary = $"Asked a decision on \"{card.Title}\": {question}",
		};
		return new Applied<BoardCard>(board with { Cards = cards }, history, card);
	});

	public BoardCard AnswerDecision(string projectId, string cardId, string decisionId, DecisionAnswerInput answer, string actor) => Mutate(projectId, board => {
		var (index, card) = RequireCardIndex(board, cardId);
		var decisionIndex = card.Decisions.FindIndex(d => d.Id == decisionId);
		if(decisionIndex < 0) throw new BoardReferenceException($"Unknown decision {decisionId}.");
		var decision = card.Decisions[decisionIndex];
		if(decision.State != BoardStates.Open) throw new BoardRequestException("That decision is already answered.");
		string? reply = null;
		if(answer.Choice is int choice) {
			if(choice < 0 || choice >= decision.Options.Count)
				throw new BoardRequestException($"choice must be 0 through {decision.Options.Count - 1}.");
			reply = decision.Options[choice].Label;
		}
		if(Clean(answer.Text) is { } text) reply = reply == null ? text : $"{reply} — {text}";
		if(reply == null) throw new BoardRequestException("Answer with a choice or text.");
		var now = DateTimeOffset.UtcNow;
		decision = decision with { State = BoardStates.Answered, Answer = reply };
		var decisions = card.Decisions.ToList();
		decisions[decisionIndex] = decision;
		card = card with { Decisions = decisions, UpdatedAt = now, UpdatedBy = actor };
		var cards = board.Cards.ToList();
		cards[index] = card;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.DecisionAnswer, CardId = card.Id,
			Summary = $"Answered \"{decision.Question}\": {reply}",
		};
		return new Applied<BoardCard>(board with { Cards = cards }, history, card);
	});

	// ---- Columns ----

	public BoardSnapshot AddColumn(string projectId, ColumnCreate create, string actor) => Mutate(projectId, board => {
		var title = Clean(create.Title) ?? throw new BoardRequestException("A column needs a non-empty title.");
		var column = new BoardColumn { Id = NewId(board.Columns.Select(c => c.Id), "col-"), Title = title, Role = Clean(create.Role) };
		var columns = board.Columns.ToList();
		var index = Math.Clamp(create.Position ?? columns.Count, 0, columns.Count);
		columns.Insert(index, column);
		var now = DateTimeOffset.UtcNow;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.ColumnCreate,
			Summary = $"Created column {column.Title}.",
		};
		return new Applied<BoardSnapshot>(board with { Columns = columns }, history, board);
	});

	public BoardSnapshot PatchColumn(string projectId, string columnId, ColumnPatch patch, string actor, int? expectedVersion = null) => Mutate(projectId, board => {
		CheckVersion(board, expectedVersion);
		var index = board.Columns.FindIndex(c => c.Id == columnId);
		if(index < 0) throw new BoardNotFoundException($"Unknown column {columnId}.");
		var column = board.Columns[index];
		var changed = new List<string>();
		if(patch.Title.Set) {
			var title = Clean(patch.Title.Value) ?? throw new BoardRequestException("A column needs a non-empty title.");
			if(title != column.Title) { column = column with { Title = title }; changed.Add("title"); }
		}
		if(patch.Role.Set) {
			var role = Clean(patch.Role.Value);
			if(role != column.Role) { column = column with { Role = role }; changed.Add("role"); }
		}
		var columns = board.Columns.ToList();
		var moved = false;
		if(patch.Position.Set) {
			columns.RemoveAt(index);
			var at = Math.Clamp(patch.Position.Value, 0, columns.Count);
			columns.Insert(at, column);
			moved = at != index;
		} else {
			columns[index] = column;
		}
		if(!moved && changed.Count == 0) return new Applied<BoardSnapshot>(board, null, board);
		var now = DateTimeOffset.UtcNow;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = moved && changed.Count == 0 ? BoardActions.ColumnMove : BoardActions.ColumnUpdate,
			Summary = moved && changed.Count == 0
				? $"Moved column {column.Title}."
				: $"Updated column {column.Title}.",
		};
		return new Applied<BoardSnapshot>(board with { Columns = columns }, history, board);
	});

	public BoardSnapshot MoveColumn(string projectId, string columnId, int position, string actor, int? expectedVersion = null) => Mutate(projectId, board => {
		CheckVersion(board, expectedVersion);
		var index = board.Columns.FindIndex(c => c.Id == columnId);
		if(index < 0) throw new BoardNotFoundException($"Unknown column {columnId}.");
		var columns = board.Columns.ToList();
		var column = columns[index];
		columns.RemoveAt(index);
		var at = Math.Clamp(position, 0, columns.Count);
		columns.Insert(at, column);
		if(at == index) return new Applied<BoardSnapshot>(board, null, board);
		var now = DateTimeOffset.UtcNow;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.ColumnMove,
			Summary = $"Moved column {column.Title} to position {at}.",
		};
		return new Applied<BoardSnapshot>(board with { Columns = columns }, history, board);
	});

	public BoardSnapshot DeleteColumn(string projectId, string columnId, string? targetColumnId, string actor, int? expectedVersion = null) => Mutate(projectId, board => {
		CheckVersion(board, expectedVersion);
		var index = board.Columns.FindIndex(c => c.Id == columnId);
		if(index < 0) throw new BoardNotFoundException($"Unknown column {columnId}.");
		if(board.Columns.Count == 1) throw new BoardRequestException("A board keeps at least one column.");
		var column = board.Columns[index];
		var held = board.Cards.Where(c => c.ColumnId == column.Id).OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
		BoardColumn? target = null;
		if(held.Count > 0) {
			var targetId = Clean(targetColumnId);
			if(targetId == null) throw new BoardRequestException("Name a target column for the cards this column still holds.");
			if(targetId == column.Id) throw new BoardReferenceException("A column cannot be its own target.");
			target = board.Columns.FirstOrDefault(c => c.Id == targetId) ?? throw new BoardReferenceException($"Unknown column {targetId}.");
		}
		var moved = new List<BoardCard>();
		if(target != null) {
			// Appending through Place keeps the target column's positions distinct and inside the window,
			// even when its last card sits at the top of the sparse range.
			moved = board.Cards.Where(c => c.ColumnId == target.Id)
				.OrderBy(c => c.Position).ThenBy(c => c.Id, StringComparer.Ordinal).ToList();
			foreach(var card in held) {
				moved.Add(card with { ColumnId = target.Id });
				Place(moved, moved.Count - 1, null);
			}
		}
		var cards = board.Cards.Where(c => c.ColumnId != column.Id && c.ColumnId != target?.Id).Concat(moved).ToList();
		var columns = board.Columns.Where(c => c.Id != column.Id).ToList();
		var now = DateTimeOffset.UtcNow;
		var history = new BoardHistoryEntry {
			At = now, Actor = actor, Action = BoardActions.ColumnDelete,
			Summary = target == null
				? $"Deleted column {column.Title}."
				: $"Deleted column {column.Title} and moved {held.Count} card(s) to {target.Title}.",
		};
		return new Applied<BoardSnapshot>(board with { Columns = columns, Cards = cards }, history, board);
	});

	// ---- History ----

	/// <summary>Newest first. Seq is the 1-based line number; pass one back as <paramref name="before"/> to page.</summary>
	public HistoryPage History(string projectId, string? cardId, int limit, int? before) {
		var project = RequireProject(projectId);
		RequireDirectory(BoardDirectory(project));
		var path = Path.Combine(BoardDirectory(project), "history.jsonl");
		if(new FileInfo(path).LinkTarget != null) throw new BoardStorageException("The board history cannot be a link.");
		var all = new List<BoardHistoryItem>();
		if(File.Exists(path)) {
			var seq = 0;
			foreach(var line in File.ReadLines(path)) {
				seq++;
				if(string.IsNullOrWhiteSpace(line)) continue;
				BoardHistoryEntry? entry;
				// A crash mid-append leaves a truncated last line; keep everything before it.
				try { entry = JsonIO.Deserialize<BoardHistoryEntry>(line); } catch(JsonException) { continue; }
				if(entry == null || (cardId != null && entry.CardId != cardId) || (before is int b && seq >= b)) continue;
				all.Add(new BoardHistoryItem(seq, entry));
			}
		}
		var ordered = all.OrderByDescending(i => i.Seq).ToList();
		var entries = ordered.Take(Math.Clamp(limit, 1, HistoryMax)).ToList();
		return new HistoryPage(entries, ordered.Count > entries.Count);
	}

	// ---- Plumbing ----

	record Applied<T>(BoardSnapshot Board, BoardHistoryEntry? History, T Result);

	T Mutate<T>(string projectId, Func<BoardSnapshot, Applied<T>> apply) {
		var project = RequireProject(projectId);
		lock(Gate(project)) {
			var board = Load(project);
			var applied = apply(board);
			if(applied.History == null) return applied.Result;
			var next = applied.Board with { Version = board.Version + 1 };
			Save(project, next);
			AppendHistory(project, applied.History with { Version = next.Version });
			// Board-returning mutations hand back the persisted snapshot with its new version.
			return applied.Result is BoardSnapshot ? (T) (object) next : applied.Result;
		}
	}

	Project RequireProject(string projectId) =>
		manager().GetProject(projectId) ?? throw new BoardNotFoundException($"No project {projectId} exists.");

	static object Gate(Project project) =>
		gates.GetOrAdd(BoardDirectory(project), _ => new object());

	static string BoardDirectory(Project project) => Path.Combine(project.Directory, "board");

	/// <summary>A linked board directory would read or write outside the project; refuse it.</summary>
	static void RequireDirectory(string dir) {
		if(new DirectoryInfo(dir).LinkTarget != null) throw new BoardStorageException("The board directory cannot be a link.");
	}

	static string EnsureBoardDirectory(Project project) {
		var dir = BoardDirectory(project);
		RequireDirectory(dir);
		if(!Directory.Exists(dir)) {
			if(OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
			// The board is the project's private record; nothing outside the service account reads it.
			else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		}
		return dir;
	}

	static BoardSnapshot Load(Project project) {
		RequireDirectory(BoardDirectory(project));
		var path = Path.Combine(BoardDirectory(project), "board.json");
		if(new FileInfo(path).LinkTarget != null) throw new BoardStorageException("The board file cannot be a link.");
		if(!File.Exists(path)) return Fresh();
		var board = JsonIO.Deserialize<BoardSnapshot>(File.ReadAllText(path))
			?? throw new BoardStorageException("board.json does not contain an object.");
		return Normalize(board);
	}

	static BoardSnapshot Fresh() => new() { Version = 0, Columns = BoardDefaults.Columns.ToList(), Cards = [] };

	static BoardSnapshot Normalize(BoardSnapshot board) => board with {
		Columns = (board.Columns ?? []).Select(c => c with { Title = c.Title ?? "", Role = Clean(c.Role) }).ToList(),
		Cards = (board.Cards ?? []).Select(NormalizeCard).ToList(),
	};

	static BoardCard NormalizeCard(BoardCard card) => card with {
		Id = card.Id ?? "", ColumnId = card.ColumnId ?? "", Title = card.Title ?? "",
		Acceptance = (card.Acceptance ?? []).Select(a => a with {
			Id = a.Id ?? "", Text = a.Text ?? "",
			State = string.IsNullOrWhiteSpace(a.State) ? BoardStates.Pending : a.State,
		}).ToList(),
		Labels = card.Labels ?? [], Links = card.Links ?? [], Dependencies = card.Dependencies ?? [],
		Evidence = card.Evidence ?? [],
		// A served status is derived, never stored: a hand-written board.json cannot smuggle one in.
		Work = (card.Work ?? []).Select(item => item.AgentStatus == null ? item : item with { AgentStatus = null }).ToList(),
		Decisions = (card.Decisions ?? []).Select(d => d with { Options = d.Options ?? [] }).ToList(),
	};

	static void Save(Project project, BoardSnapshot board) =>
		AtomicFile.Write(Path.Combine(EnsureBoardDirectory(project), "board.json"), JsonIO.Serialize(board, indented: true));

	static void AppendHistory(Project project, BoardHistoryEntry entry) {
		var dir = EnsureBoardDirectory(project);
		var path = Path.Combine(dir, "history.jsonl");
		if(new FileInfo(path).LinkTarget != null) throw new BoardStorageException("The board history cannot be a link.");
		using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
		// A crash can leave a truncated last line; terminate it so this entry stays readable.
		if(stream.Length > 0) {
			stream.Seek(-1, SeekOrigin.End);
			if(stream.ReadByte() != '\n') stream.WriteByte((byte) '\n');
		}
		stream.Seek(0, SeekOrigin.End);
		stream.Write(Encoding.UTF8.GetBytes(JsonIO.Serialize(entry) + "\n"));
		stream.Flush(flushToDisk: true);
	}

	static void CheckVersion(BoardSnapshot board, int? expected) {
		if(expected is int version && version != board.Version)
			throw new BoardVersionConflict($"The board moved from version {version} to {board.Version}.", board.Version);
	}

	static (int Index, BoardCard Card) RequireCardIndex(BoardSnapshot board, string cardId) {
		var index = board.Cards.FindIndex(c => c.Id == cardId);
		return index < 0 ? throw new BoardNotFoundException($"Unknown card {cardId}.") : (index, board.Cards[index]);
	}

	static void RequireCard(BoardSnapshot board, string cardId, string role) {
		if(board.Cards.All(c => c.Id != cardId))
			throw new BoardReferenceException($"Unknown {role} card {cardId}.");
	}

	/// <summary>Trimmed text, or null for blank input: blank and null both mean "no value".</summary>
	static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

	static List<AcceptanceItem> NormalizeAcceptance(List<AcceptanceItem>? items) {
		var result = new List<AcceptanceItem>();
		foreach(var item in items ?? []) {
			var text = Clean(item.Text) ?? throw new BoardRequestException("Every acceptance criterion needs text.");
			var id = string.IsNullOrWhiteSpace(item.Id) || result.Any(r => r.Id == item.Id) ? null : item.Id;
			result.Add(item with {
				Id = id ?? NextId(result.Select(r => r.Id), "ac-"), Text = text,
				State = string.IsNullOrWhiteSpace(item.State) ? BoardStates.Pending
					: item.State.Trim().Equals(BoardStates.Met, StringComparison.OrdinalIgnoreCase) ? BoardStates.Met : item.State.Trim(),
			});
		}
		return result;
	}

	static List<string> NormalizeLabels(List<string>? labels) =>
		(labels ?? []).Select(Clean).OfType<string>().Distinct(StringComparer.Ordinal).ToList();

	static List<BoardLink> NormalizeLinks(List<BoardLink>? links) => (links ?? []).Select(link => new BoardLink {
		Kind = Clean(link.Kind) ?? throw new BoardRequestException("Every link needs a kind."),
		Target = Clean(link.Target) ?? throw new BoardRequestException("Every link needs a target."),
		Title = Clean(link.Title),
	}).ToList();

	static List<CardDependency> NormalizeDependencies(BoardSnapshot board, string cardId, List<CardDependency>? dependencies) {
		var result = new List<CardDependency>();
		foreach(var dependency in dependencies ?? []) {
			var id = Clean(dependency.CardId) ?? throw new BoardRequestException("Every dependency needs a cardId.");
			if(id == cardId) throw new BoardReferenceException("A card cannot depend on itself.");
			RequireCard(board, id, "dependency");
			if(result.Any(d => d.CardId == id)) continue;
			result.Add(dependency with { CardId = id, Kind = Clean(dependency.Kind) ?? "blocks" });
		}
		return result;
	}

	static int IndexFor(List<BoardCard> ordered, int requested) {
		var index = ordered.FindIndex(c => c.Position >= requested);
		return index < 0 ? ordered.Count : index;
	}

	/// <summary>Positions the card at <paramref name="index"/> sparsely, renumbering the column when there is no room.</summary>
	static void Place(List<BoardCard> ordered, int index, int? requested) {
		int? previous = index > 0 ? ordered[index - 1].Position : null;
		int? next = index + 1 < ordered.Count ? ordered[index + 1].Position : null;
		int position;
		if(requested is int value && (previous == null || value > previous) && (next == null || value < next)) position = value;
		else if(previous == null && next == null) position = BoardDefaults.PositionStep;
		else if(previous == null) position = next!.Value / 2;
		else if(next == null) position = previous.Value + BoardDefaults.PositionStep;
		else if(next.Value - previous.Value >= 2) position = previous.Value + (next.Value - previous.Value) / 2;
		else position = previous.Value;
		ordered[index] = ordered[index] with { Position = position };
		var collision = ordered.Select(c => c.Position).Distinct().Count() != ordered.Count;
		var window = ordered.Any(c => c.Position < 1 || c.Position > BoardDefaults.MaxPosition);
		if(position < 1 || window || collision)
			for(var i = 0; i < ordered.Count; i++)
				ordered[i] = ordered[i] with { Position = BoardDefaults.PositionStep * (i + 1) };
	}

	/// <summary>Trimmed, case-insensitive text equality: what "identical evidence" means for a mechanical append.</summary>
	static bool SameText(string? a, string? b) =>
		string.Equals((a ?? "").Trim(), (b ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

	static bool Same<T>(IReadOnlyList<T> a, IReadOnlyList<T> b) =>
		a.Count == b.Count && a.Zip(b, (x, y) => EqualityComparer<T>.Default.Equals(x, y)).All(same => same);

	static string NextId(IEnumerable<string> taken, string prefix) {
		var used = taken.ToHashSet(StringComparer.Ordinal);
		var next = 1;
		foreach(var id in used)
			if(id.StartsWith(prefix, StringComparison.Ordinal) && int.TryParse(id.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= next)
				next = number + 1;
		while(used.Contains(prefix + next.ToString(CultureInfo.InvariantCulture))) next++;
		return prefix + next.ToString(CultureInfo.InvariantCulture);
	}

	static string NewId(IEnumerable<string> taken, string prefix) {
		var used = taken.ToHashSet(StringComparer.Ordinal);
		// Ids are never reused, and six bytes of randomness collide far later than a board lives.
		while(true) {
			var id = prefix + Guid.NewGuid().ToString("N")[..8];
			if(!used.Contains(id)) return id;
		}
	}
}
