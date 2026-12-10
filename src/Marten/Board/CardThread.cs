using System.Text;
using System.Text.Json;
using Marten.Projects;
using Marten.Storage;

namespace Marten.Board;

/// <summary>Who wrote a thread message: the operator from the card's UI, or an agent replying with card_reply.</summary>
public static class ThreadRoles {
	public const string Sera = "sera";
	public const string Agent = "agent";
}

/// <summary>One line of board/cards/&lt;cardId&gt;/conversation.jsonl. Exactly these keys are written.</summary>
public sealed record ThreadMessage {
	public int Seq { get; init; }
	public DateTimeOffset At { get; init; }
	public string Role { get; init; } = ThreadRoles.Agent;
	public string? Author { get; init; }
	public string Text { get; init; } = "";
}

/// <summary>A page of a card's thread, oldest first. HasOlder says the thread holds messages before this page.</summary>
public sealed record ThreadPage(List<ThreadMessage> Messages, int LastSeq, bool HasOlder);

/// <summary>The body of a posted message: {text}.</summary>
public sealed record ThreadPost {
	public string Text { get; init; } = "";
}

/// <summary>
/// A card's conversation, stored apart from board.json so chat never bumps the board's version. Appends take one
/// line, flushed to disk, under the same per-board lock as the board itself. A message's seq is its 1-based line
/// number, so a read pages by that cursor and a damaged line only leaves a gap.
/// </summary>
public sealed partial class BoardStore {
	/// <summary>A message is trimmed and at most 8 KiB of UTF-8 bytes (what the UI counts); an empty one is refused.</summary>
	public const int ThreadTextMax = 8 * 1024;
	public const int ThreadDefault = 50, ThreadLimit = 200;

	/// <summary>Append one message to a card's thread. An archived card keeps its thread readable and writable.</summary>
	public ThreadMessage Append(string projectId, string cardId, string role, string? author, string? text) {
		var project = RequireProject(projectId);
		var clean = Clean(text) ?? throw new BoardRequestException("A message needs text.");
		var bytes = Encoding.UTF8.GetByteCount(clean);
		if(bytes > ThreadTextMax)
			throw new BoardRequestException($"A message is at most {ThreadTextMax:N0} UTF-8 bytes; this one is {bytes:N0}.");
		lock(Gate(project)) {
			RequireExistingCard(project, cardId);
			var path = ThreadFile(project, cardId, create: true);
			var message = new ThreadMessage {
				Seq = ThreadLineCount(path) + 1, At = DateTimeOffset.UtcNow,
				Role = Clean(role) ?? ThreadRoles.Agent, Author = Clean(author), Text = clean,
			};
			ThreadAppend(path, message);
			return message;
		}
	}

	/// <summary>
	/// A page of the thread, oldest first. With no cursor it is the newest page; <paramref name="after"/> moves the
	/// window forward (live catch-up) and <paramref name="before"/> ends it just before a seq (older paging). Both are
	/// exclusive, and the page keeps the newest messages that fit. <paramref name="limit"/> defaults to 50 and is capped
	/// at 200. LastSeq is the thread's newest seq whatever the window, so a catch-up cursor never runs backwards.
	/// </summary>
	public ThreadPage Messages(string projectId, string cardId, int? after = null, int? limit = null, int? before = null) {
		var project = RequireProject(projectId);
		var size = Math.Clamp(limit ?? ThreadDefault, 1, ThreadLimit);
		var cursor = after is int floor && floor > 0 ? floor : 0;
		var ceiling = before is int roof && roof > 0 ? roof : int.MaxValue;
		lock(Gate(project)) {
			RequireExistingCard(project, cardId);
			var path = ThreadFile(project, cardId, create: false);
			var window = new Queue<ThreadMessage>();
			var lastSeq = 0;
			var older = false;
			var line = 0;
			if(File.Exists(path))
				foreach(var text in File.ReadLines(path)) {
					line++;
					if(string.IsNullOrWhiteSpace(text)) continue;
					ThreadMessage? message;
					// A crash mid-append leaves a truncated last line; keep everything before it.
					try { message = JsonIO.Deserialize<ThreadMessage>(text); } catch(JsonException) { continue; }
					if(message == null || string.IsNullOrWhiteSpace(message.Text)) continue;
					if(message.Seq <= 0) message = message with { Seq = line };
					lastSeq = Math.Max(lastSeq, message.Seq);
					if(message.Seq >= ceiling) continue;
					if(message.Seq <= cursor) { older = true; continue; }
					window.Enqueue(message);
					while(window.Count > size) { window.Dequeue(); older = true; }
				}
			return new ThreadPage([..window], lastSeq, older);
		}
	}

	// ---- Thread plumbing ----

	static void RequireExistingCard(Project project, string cardId) {
		if(Load(project).Cards.All(c => c.Id != cardId)) throw new BoardNotFoundException($"Unknown card {cardId}.");
	}

	/// <summary>board/cards/&lt;cardId&gt;/conversation.jsonl, refusing any link on the way and creating privately when asked.</summary>
	static string ThreadFile(Project project, string cardId, bool create) {
		if(cardId.Length == 0 || cardId is "." or ".." || cardId.IndexOfAny(['/', '\\', '\0']) >= 0)
			throw new BoardStorageException($"The card id \"{cardId}\" cannot name a conversation file.");
		RequireDirectory(BoardDirectory(project));
		var cards = Path.Combine(BoardDirectory(project), "cards");
		var dir = Path.Combine(cards, cardId);
		if(create) {
			EnsureBoardDirectory(project);
			PrivateDirectory(cards);
			PrivateDirectory(dir);
		} else {
			if(new DirectoryInfo(cards).LinkTarget != null) throw new BoardStorageException("The board's cards directory cannot be a link.");
			if(new DirectoryInfo(dir).LinkTarget != null) throw new BoardStorageException("A card's conversation directory cannot be a link.");
		}
		var path = Path.Combine(dir, "conversation.jsonl");
		if(new FileInfo(path).LinkTarget != null) throw new BoardStorageException("A card's conversation cannot be a link.");
		return path;
	}

	static void PrivateDirectory(string dir) {
		if(Directory.Exists(dir)) return;
		// A conversation is the project's private record; nothing outside the service account reads it.
		if(OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
		else Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
	}

	/// <summary>Lines in the file, counting a trailing partial line: it keeps its seq and the next append terminates it.</summary>
	static int ThreadLineCount(string path) {
		if(!File.Exists(path)) return 0;
		var count = 0;
		var newline = true;
		var buffer = new byte[64 * 1024];
		using(var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
			int read;
			while((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
				count += buffer.AsSpan(0, read).Count((byte) '\n');
				newline = buffer[read - 1] == '\n';
			}
		}
		return newline ? count : count + 1;
	}

	static void ThreadAppend(string path, ThreadMessage message) {
		using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
		// A crash can leave a truncated last line; terminate it so this message stays readable.
		if(stream.Length > 0) {
			stream.Seek(-1, SeekOrigin.End);
			if(stream.ReadByte() != '\n') stream.WriteByte((byte) '\n');
		}
		stream.Seek(0, SeekOrigin.End);
		stream.Write(Encoding.UTF8.GetBytes(JsonIO.Serialize(message) + "\n"));
		stream.Flush(flushToDisk: true);
	}
}
