using Marten.Agents;

namespace Marten.Board;

/// <summary>
/// The whole of the coupling between a done task and the cards that name it. A task carrying a completion check
/// reports its pass as one test evidence item on each card in its own project whose work items name it; nothing
/// else changes, and no card ever owns a task. This is mechanical and best effort: a board that is missing,
/// damaged or busy is logged and skipped, because the task's own record is the thing being kept.
/// </summary>
public static class TaskEvidence {
	/// <summary>How many cards one completion may write to; a board naming the task more widely is truncated.</summary>
	internal const int MaxCards = 5;

	/// <summary>The evidence kind a passing completion check records.</summary>
	public const string Kind = "test";

	/// <summary>
	/// Record one passing check on every card that names the task. Each card is read, then written in its own
	/// mutation, so no board lock is held while another runs and each card moves at most one version.
	/// </summary>
	public static void Record(AgentManager manager, Agent owner, TaskItem task) {
		if(owner.Info.ProjectId is not { } projectId || manager.Boards is not { } store || string.IsNullOrWhiteSpace(task.Check))
			return;
		try {
			var named = store.Read(projectId, includeArchived: true).Cards
				.Where(card => card.Work.Any(work => BoardWorkKinds.NamesTask(work, owner.Info.Id, task.Id)))
				.Select(card => card.Id)
				.Take(MaxCards + 1)
				.ToList();
			if(named.Count == 0) return;
			if(named.Count > MaxCards) {
				named.RemoveRange(MaxCards, named.Count - MaxCards);
				Console.Error.WriteLine($"Board evidence for {owner.Info.Id} task #{task.Id} is named by more than {MaxCards} cards; the rest were skipped.");
			}
			var add = new EvidenceAdd {
				Kind = Kind,
				Target = task.Check,
				Summary = $"Task #{task.Id} \"{task.Title}\" on {owner.Info.Name} ({owner.Info.Id}) passed its completion check.",
			};
			var by = $"{owner.Info.Name} ({owner.Info.Id})";
			foreach(var cardId in named) store.AddEvidenceOnce(projectId, cardId, add, by, automatic: true);
		} catch(Exception e) {
			// Evidence is never worth a failed completion, whatever the board's problem turns out to be.
			Console.Error.WriteLine($"Board evidence for {owner.Info.Id} task #{task.Id} was skipped ({e.GetType().Name}): {e.Message}");
		}
	}
}
