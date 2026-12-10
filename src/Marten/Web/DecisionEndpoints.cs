using System.Text.Json;
using Marten.Agents;
using Marten.Board;
using Marten.Projects;

namespace Marten.Web;

/// <summary>
/// The decision inbox in docs/kanban.md phase 2c: every open decision across the projects, the ones that block first.
/// It is a read and nothing else. Answering is the card's own route, so the inbox grants no authority a card lacks,
/// and reading never writes a board, moves a version or creates one.
/// </summary>
internal static class DecisionEndpoints {
	/// <summary>One read serves at most this many decisions; the newest are kept, so a truncated inbox holds the new questions.</summary>
	const int DefaultLimit = 200, MaxLimit = 200;

	public static void MapDecisions(this RouteGroupBuilder api, AgentManager manager) {
		var routes = api.MapGroup("/decisions");
		routes.AddEndpointFilter(async (context, next) => {
			context.HttpContext.Response.Headers.CacheControl = "no-store";
			return await next(context);
		});

		routes.MapGet("", (string? projectId, int? limit) => Run(() =>
			Results.Ok(Open(manager, projectId, limit)))).AllowPaired();
	}

	/// <summary>
	/// Open decisions across every project, blocking first and then the oldest. A limited read selects the newest
	/// decisions first, so the cap drops the oldest questions rather than the ones just raised. A project with no board
	/// has no decisions, and one whose board cannot be read is skipped: the inbox is never fatal for a single project.
	/// </summary>
	static List<object> Open(AgentManager manager, string? projectId, int? limit) {
		var store = manager.Boards ?? throw new InvalidOperationException("The board store is not configured.");
		var cap = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
		var requested = projectId?.Trim();
		IEnumerable<Project> projects = string.IsNullOrEmpty(requested)
			? manager.Projects
			: [manager.GetProject(requested) ?? throw new BoardNotFoundException($"No project {requested} exists.")];
		// Trim to the cap after each project, so the scan holds at most a few hundred entries however many exist.
		var newest = new List<InboxDecision>();
		foreach(var project in projects) {
			try {
				newest.AddRange(Open(store, project).ToList());
			} catch(Exception e) when(e is BoardException or JsonException or IOException) {
				// A missing, damaged or unreadable board is that project's trouble; the rest of the inbox still answers.
				continue;
			}
			if(newest.Count > cap) {
				newest.Sort(NewestFirst);
				newest.RemoveRange(cap, newest.Count - cap);
			}
		}
		newest.Sort(UrgentFirst);
		return newest.Select(Served).ToList();
	}

	/// <summary>
	/// Every open decision on one project's board, archived cards included: the contract keys the inbox on a decision
	/// still being open, and a card being archived does not answer its question.
	/// </summary>
	static IEnumerable<InboxDecision> Open(BoardStore store, Project project) =>
		from card in store.Read(project.Info.Id, includeArchived: true).Cards
		from decision in card.Decisions
		where decision.State == BoardStates.Open
		select new InboxDecision(project.Info.Id, project.Info.Name, card.Id, card.Title, card.ColumnId,
			decision.Id, decision.Question, decision.Context, decision.Options, decision.Recommendation, decision.Blocking, decision.At);

	/// <summary>Newest first, with the ids as a stable tiebreak so two decisions taken in the same instant still order.</summary>
	static int NewestFirst(InboxDecision a, InboxDecision b) {
		var order = b.At.CompareTo(a.At);
		if(order != 0) return order;
		order = string.CompareOrdinal(a.ProjectId, b.ProjectId);
		if(order != 0) return order;
		order = string.CompareOrdinal(a.CardId, b.CardId);
		return order != 0 ? order : string.CompareOrdinal(a.DecisionId, b.DecisionId);
	}

	/// <summary>Blocking decisions first, then the oldest, with the same tiebreak as the selection.</summary>
	static int UrgentFirst(InboxDecision a, InboxDecision b) {
		if(a.Blocking != b.Blocking) return a.Blocking ? -1 : 1;
		var order = a.At.CompareTo(b.At);
		if(order != 0) return order;
		order = string.CompareOrdinal(a.ProjectId, b.ProjectId);
		if(order != 0) return order;
		order = string.CompareOrdinal(a.CardId, b.CardId);
		return order != 0 ? order : string.CompareOrdinal(a.DecisionId, b.DecisionId);
	}

	/// <summary>One inbox entry, exactly the shape docs/kanban.md lists. A project's labels have no home in Marten yet.</summary>
	static object Served(InboxDecision decision) => new {
		decision.ProjectId, decision.ProjectName, projectLabels = Array.Empty<string>(),
		decision.CardId, decision.CardTitle, decision.ColumnId, decision.DecisionId,
		decision.Question, decision.Context,
		options = decision.Options.Select(o => new { label = o.Label, description = o.Description }).ToList(),
		decision.Recommendation, decision.Blocking, decision.At,
	};

	static IResult Run(Func<IResult> action) {
		try { return action(); }
		catch(BoardNotFoundException e) { return Results.Problem(e.Message, statusCode: StatusCodes.Status404NotFound); }
	}

	/// <summary>An open decision with the project and card it came from, before it is shaped for the response.</summary>
	sealed record InboxDecision(
		string ProjectId, string ProjectName, string CardId, string CardTitle, string ColumnId,
		string DecisionId, string Question, string? Context, List<DecisionOption> Options,
		string? Recommendation, bool Blocking, DateTimeOffset At);
}
