using System.Text.Json;
using Marten.Agents;
using Marten.Board;
using Marten.Projects;

namespace Marten.Web;

/// <summary>
/// The cross-project overview in docs/kanban.md phase 3a: where every project stands and what is waiting on a person,
/// in one read. It serves counts only, obtained from <see cref="BoardStore.Summarize"/>; it never reads another
/// agent's tasks, never serves a card, never writes a board and never creates one. Every action a client can take from
/// the page is a plain navigation into an existing board or the decision inbox, so the overview grants nothing.
/// </summary>
internal static class OverviewEndpoints {
	/// <summary>
	/// One read summarises at most this many projects, in the order the manager keeps them (oldest first), so a home
	/// with an unbounded number of projects still answers with a small, bounded response.
	/// </summary>
	const int MaxProjects = 200;

	public static void MapOverview(this RouteGroupBuilder api, AgentManager manager) {
		var routes = api.MapGroup("/overview");
		routes.AddEndpointFilter(async (context, next) => {
			context.HttpContext.Response.Headers.CacheControl = "no-store";
			return await next(context);
		});

		routes.MapGet("", () => Results.Ok(Overview(manager))).AllowPaired();
	}

	/// <summary>
	/// Every project, in the manager's order: a board becomes its counts, no board is <c>hasBoard: false</c> with no
	/// counts, and a board that cannot be read is <c>unavailable: true</c> rather than failing the whole page. A
	/// project's labels have no home in Marten yet, so they are served empty as the decision inbox does.
	/// </summary>
	static object Overview(AgentManager manager) {
		var store = manager.Boards ?? throw new InvalidOperationException("The board store is not configured.");
		var projects = new List<object>();
		var blocking = 0;
		foreach(var project in manager.Projects.Take(MaxProjects)) {
			var id = project.Info.Id;
			try {
				if(store.Summarize(id) is not { } summary) {
					projects.Add(Served(project, summary: null, unavailable: false));
					continue;
				}
				blocking += summary.BlockingDecisions;
				projects.Add(Served(project, summary, unavailable: false));
			} catch(Exception e) when(e is BoardException or JsonException or IOException or UnauthorizedAccessException) {
				// One damaged, linked or unreadable board is that project's trouble; the rest of the overview still answers.
				projects.Add(Served(project, summary: null, unavailable: true));
			}
		}
		return new {
			projects,
			blockingDecisions = blocking,
			// "Working" is the live running state; waiting, paused and errored agents are not at work on anything.
			agentsWorking = manager.Agents.Count(a => !a.Info.Closed && a.Status == AgentStatus.Running),
		};
	}

	/// <summary>
	/// One project's row, exactly the shape docs/kanban.md lists: a board's counts, or the two states that have no
	/// counts. An unavailable entry still says it has a board, because the project has one and only reading it failed.
	/// </summary>
	static object Served(Project project, BoardSummary? summary, bool unavailable) {
		string[] labels = [];
		if(unavailable)
			return new { projectId = project.Info.Id, name = project.Info.Name, labels, hasBoard = true, unavailable = true };
		if(summary is null)
			return new { projectId = project.Info.Id, name = project.Info.Name, labels, hasBoard = false };
		return new {
			projectId = project.Info.Id,
			name = project.Info.Name,
			labels,
			hasBoard = true,
			summary.Version,
			summary.UpdatedAt,
			columns = summary.Columns.Select(c => new { c.Id, c.Title, c.Position, c.CardCount, c.ArchivedCount }).ToList(),
			cards = new { summary.Cards.Total, summary.Cards.Open, summary.Cards.Archived },
			acceptance = new { summary.Acceptance.Met, summary.Acceptance.Total },
			summary.BlockingDecisions,
			summary.LastActivity,
		};
	}
}
