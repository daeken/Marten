using Marten.Storage;
using Marten.Tools;

namespace Marten.Agents;

/// <summary>Process-wide limits, independent of projects and providers.</summary>
internal sealed class ResourceSlots(Config config, object admissionGate) {
	public SlotPool Agents { get; } = new(config.MaxRunningAgents, admissionGate);
	public SlotPool Models { get; } = new(config.MaxConcurrentModelCalls, admissionGate);
	readonly Dictionary<string, CommandSlotPool> named = config.Slots.ToDictionary(p => p.Key,
		p => p.Value > 0 && !string.IsNullOrWhiteSpace(p.Key) ? new CommandSlotPool(p.Value)
			: throw new ArgumentException($"Command slot '{p.Key}' must have a name and positive capacity."), StringComparer.Ordinal);

	public string[] Names => named.Keys.ToArray();

	public CommandSlotPool Named(string name) => named.TryGetValue(name, out var pool) ? pool
		: throw new ToolException($"Unknown command slot '{name}'. Configure it in config.json. Available: {string.Join(", ", named.Keys)}.");
}

internal sealed class SlotPool(int limit, object? admissionGate = null) {
	readonly object gate = admissionGate ?? new();
	readonly LinkedList<Waiter> queue = new();
	int capacity = Nonnegative(limit);
	long inUse;

	static int Nonnegative(int value) => value >= 0 ? value
		: throw new ArgumentOutOfRangeException(nameof(value), "Resource limits cannot be negative.");
	bool HasSpace => capacity == 0 || inUse < capacity;

	public void Resize(int limit) {
		lock(gate) {
			capacity = Nonnegative(limit);
			GrantQueued();
		}
	}

	public async Task<IDisposable> Take(Action onWait, CancellationToken ct) {
		LinkedListNode<Waiter> node;
		lock(gate) {
			ct.ThrowIfCancellationRequested();
			if(queue.Count == 0 && HasSpace) return Grant();
			node = queue.AddLast(new Waiter(ct));
		}
		// Status publication and registration disposal can call/wait for other code: never do them under gate.
		using var registration = ct.UnsafeRegister(_ => Cancel(node), null);
		var pending = node.Value.Completion.Task;
		try { onWait(); }
		catch {
			Cancel(node);
			// A grant may have won while the status callback was running.
			if(pending.IsCompletedSuccessfully) pending.Result.Dispose();
			throw;
		}
		return await pending.ConfigureAwait(false);
	}

	void Cancel(LinkedListNode<Waiter> node) {
		lock(gate) {
			if(node.List == null) return; // Grant (or prior cancellation) already won.
			queue.Remove(node);
			node.Value.Completion.SetCanceled(node.Value.Token);
			GrantQueued();
		}
	}

	IDisposable Grant() {
		inUse++; // Count even while unlimited: the next finite limit must account for these leases.
		return new Lease(this);
	}

	void GrantQueued() {
		while(HasSpace && queue.First is { } node) {
			queue.RemoveFirst();
			var waiter = node.Value;
			if(waiter.Token.IsCancellationRequested) waiter.Completion.SetCanceled(waiter.Token);
			else waiter.Completion.SetResult(Grant());
		}
	}

	void Release() {
		lock(gate) {
			inUse--;
			GrantQueued();
		}
	}

	sealed record Waiter(CancellationToken Token) {
		public TaskCompletionSource<IDisposable> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	sealed class Lease(SlotPool pool) : IDisposable {
		SlotPool? held = pool;
		public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
	}
}

/// <summary>Fixed-capacity, opt-in command slots; not part of live resizing.</summary>
internal sealed class CommandSlotPool(int limit) {
	readonly SemaphoreSlim semaphore = new(limit, limit);

	public async Task<IDisposable> Take(Action onWait, CancellationToken ct) {
		ct.ThrowIfCancellationRequested();
		if(!semaphore.Wait(0, ct)) {
			onWait();
			await semaphore.WaitAsync(ct);
		}
		return new Lease(semaphore);
	}

	sealed class Lease(SemaphoreSlim? semaphore) : IDisposable {
		SemaphoreSlim? held = semaphore;
		public void Dispose() => Interlocked.Exchange(ref held, null)?.Release();
	}
}
