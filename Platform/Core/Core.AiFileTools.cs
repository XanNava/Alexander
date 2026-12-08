using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Core;

// The file tools an AI step can use (Anthropic tool use), only inside the
// step's folders (roots): the worker's folder, folder variables, and
// folders named in the instruction or your answers.
// - Looking: list a folder, read a file (text with line numbers; images and
//   PDFs as themselves, for the AI to see), search files for text. What's
//   returned counts toward per-step limits, so a step can't read a whole drive.
// - Making: create a folder, write a new file, copy a file or folder to a
//   new place, edit a file this step made.
// - Permissions (AiFilePermissions; unsafe mode = all) say where it may
//   create, overwrite, edit, rename, move and delete: inside AI folders
//   (internal: folders AI steps made, marked with MarkerName) and/or
//   anywhere else (external). Each change is backed up first (Alexander's
//   trash folder), so it can be put back.
// - Running: run a command line in one of the folders (builds, tests, git).
//   Not undoable.
// Changes lists how to undo each change, newest last; AiAsker puts them on
// /undo as one step.
internal sealed class AiFileTools(IReadOnlyList<string> roots, AiFilePermissions? permissions = null, string? trashRoot = null, CancellationToken cancellationToken = default) {
	private readonly AiFilePermissions may = permissions ?? AiFilePermissions.Default;

	// Per step: about 150,000 tokens of file text, all calls together.
	public const int MaxCharsPerStep = 600_000;

	// Per step, for copies: files and bytes, all copies together.
	public const int MaxCopyFiles = 5000;
	public const long MaxCopyBytes = 500L * 1024 * 1024;
	private const int MaxWriteChars = 1_000_000;

	// Images and PDFs: sent whole (base64), and resent every round, so the
	// request stays under the API's 32 MB.
	private const long MaxImageBytes = 3_750_000;
	private const long MaxMediaBytesPerStep = 15_000_000;
	private const int MaxPdfPagesPerStep = 100;
	private const int TokensPerPdfPage = 2500;

	private const int DefaultCommandSeconds = 120;
	private const int MaxCommandSeconds = 600;
	private const int MaxCommandOutput = 30_000;

	private const int MaxReadLines = 2000;
	private const int DefaultReadLines = 400;
	private const int MaxFileBytes = 5_000_000;
	private const int MaxMatches = 150;
	private const int MaxSearchFiles = 5000;
	private const int MaxListed = 400;
	private const int MaxFilesPerFolder = 40;

	private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) {
		".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "Library", "Temp", "Logs", "UserSettings", "Build", "Builds", "__pycache__"
	};

	private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase) {
		[".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp"
	};

	private readonly List<string> allowed = roots
		.Where(root => !string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
		.Select(root => Path.GetFullPath(root).TrimEnd('\\', '/'))
		.Distinct(StringComparer.OrdinalIgnoreCase)
		.ToList();

	private int used;
	private int copiedFiles;
	private long copiedBytes;
	private long mediaBytes;
	private int pdfPages;

	// Files this step made or copied: it may always change these.
	private readonly HashSet<string> own = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<Change> changes = [];

	// One change and how to undo it: Undo returns null when done, else why
	// it was left (it changed since, something new is in the way).
	public sealed record Change(string Path, Func<string?> Undo);

	public IReadOnlyList<Change> Changes => [.. changes];

	// What it looked at, made and ran, for the step's output ("read
	// Assets\X.cs, lines 1-400 of 812", "created Packages\x\package.json").
	public List<string> Log { get; } = [];

	// The files it made or changed, for the step's file log: full path and
	// what happened ("created", "copied", "edited, replaced"...), in the order
	// first touched.
	private readonly List<(string Path, List<string> Actions)> touched = [];

	public IReadOnlyList<(string Path, string Action)> Files =>
		touched.Select(file => (file.Path, string.Join(", ", file.Actions))).ToList();

	private void NoteFile(string path, string action) {
		var index = touched.FindIndex(file => string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase));

		if (index < 0) {
			touched.Add((path, [action]));
		} else if (!touched[index].Actions.Contains(action)) {
			touched[index].Actions.Add(action);
		}
	}

	public IReadOnlyList<string> Roots => allowed;

	public bool HasRoots => allowed.Count > 0;

	public AiFilePermissions Permissions => may;

	// Images and PDFs in the conversation: their base64 length (to leave out
	// of the size estimate) and roughly what they cost in tokens instead.
	public long MediaDataChars { get; private set; }

	public int MediaTokens { get; private set; }

	public static JsonArray Definitions(AiFilePermissions? permissions = null) {
		var may = permissions ?? AiFilePermissions.Default;

		static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) {
			return new JsonObject {
				["name"] = name,
				["description"] = description,
				["input_schema"] = new JsonObject {
					["type"] = "object",
					["properties"] = properties,
					["required"] = new JsonArray(required.Select(item => (JsonNode)item).ToArray())
				}
			};
		}

		static JsonObject Property(string type, string description) => new() { ["type"] = type, ["description"] = description };

		var tools = new JsonArray {
			Tool("list_folder",
				"Lists a folder's subfolders and files (names and sizes), a few levels deep. Build output and caches (bin, obj, .git, Library...) aren't walked, and Unity .meta files are left out.",
				new JsonObject {
					["path"] = Property("string", "The folder: an absolute path, or relative to the first allowed folder."),
					["depth"] = Property("integer", "How many levels to go down, 1-4 (default 2).")
				}, "path"),
			Tool("read_file",
				"Reads a file. Text comes with line numbers; long files come in parts (give start_line to read on). Images (png, jpg, gif, webp) and PDFs come as themselves, so you can see them.",
				new JsonObject {
					["path"] = Property("string", "The file: an absolute path, or relative to the first allowed folder."),
					["start_line"] = Property("integer", "First line to read (default 1)."),
					["max_lines"] = Property("integer", $"How many lines (default {DefaultReadLines}, at most {MaxReadLines}).")
				}, "path"),
			Tool("find_in_files",
				"Searches the text files under a folder for a word or phrase (not case-sensitive) and returns each match as path:line: text. Use it to find where a class, method or asset is defined or used.",
				new JsonObject {
					["path"] = Property("string", "The folder to search under."),
					["text"] = Property("string", "What to look for."),
					["file_pattern"] = Property("string", "Which files, like *.cs or *.asset (default: all text files).")
				}, "path", "text"),
			Tool("create_folder",
				"Creates a new folder (and any missing folders above it). Does nothing if it already exists. " +
				"A new folder made in a folder that isn't inside an AI folder becomes an AI folder (only one per folder), and everything in it is internal.",
				new JsonObject {
					["path"] = Property("string", "The new folder: an absolute path, or relative to the first allowed folder.")
				}, "path"),
			Tool("write_file",
				(may.Overwrite.Any
					? $"Writes a text file (folders above it are created), replacing it if it exists - the old one is backed up; replacing is allowed {may.Overwrite.Describe()}."
					: "Writes a NEW text file (folders above it are created). It can't overwrite a file that already exists - except one you made earlier in this step.") +
				$" Making new files is allowed {may.Create.Describe()}. To change part of a file, prefer edit_file.",
				new JsonObject {
					["path"] = Property("string", "The file: an absolute path, or relative to the first allowed folder."),
					["content"] = Property("string", "The whole text of the file.")
				}, "path", "content"),
			Tool("copy_path",
				$"Copies a file, or a folder with everything in it (Unity .meta files included), to a new place. The destination must not exist yet. At most {MaxCopyFiles:N0} files / {MaxCopyBytes / (1024 * 1024)} MB per step.",
				new JsonObject {
					["from"] = Property("string", "The file or folder to copy."),
					["to"] = Property("string", "Where the copy goes - its full new path (not the folder to put it in).")
				}, "from", "to"),
			Tool("edit_file",
				(may.Edit.Any
					? $"Replaces text in a text file (the old version is backed up). Allowed {may.Edit.Describe()}, and always in files you made this step."
					: "Replaces text in a file you made or copied earlier in this step (never in the user's own files).") +
				" old_text must appear exactly once, unless replace_all is true.",
				new JsonObject {
					["path"] = Property("string", "The file to edit."),
					["old_text"] = Property("string", "The exact text to replace, including whitespace."),
					["new_text"] = Property("string", "What to put instead (empty to remove it)."),
					["replace_all"] = Property("boolean", "Replace every occurrence (default false).")
				}, "path", "old_text", "new_text"),
			Tool("run_command",
				"Runs a command line (Windows cmd) in one of the allowed folders and returns its exit code and output (stdout and stderr; the end, if it's long). For builds, tests, git and other tools. It can't be undone" +
				(may.IsAll ? "." : ". Don't use it to make or change files where this worker's permissions (in the system prompt) don't allow it.") +
				" Nothing can be typed into it, so use non-interactive options.",
				new JsonObject {
					["command"] = Property("string", "The command line, like: dotnet build MyApp.csproj"),
					["folder"] = Property("string", "The folder to run it in (default: the first allowed folder)."),
					["timeout_seconds"] = Property("integer", $"Stop it after this long (default {DefaultCommandSeconds}, at most {MaxCommandSeconds}).")
				}, "command")
		};

		if (may.MayMoveOrRename) {
			tools.Add(Tool("move_path",
				$"Moves or renames a file or folder. Renaming (same folder) is allowed {may.Rename.Describe()}; moving to another folder {may.Move.Describe()} (and the new place must allow making things there). " +
				"Always allowed for what you made this step. The destination must not exist yet.",
				new JsonObject {
					["from"] = Property("string", "The file or folder to move."),
					["to"] = Property("string", "Its full new path.")
				}, "from", "to"));
		}

		if (may.Delete.Any) {
			tools.Add(Tool("delete_path",
				$"Deletes a file or folder (with everything in it). It goes to Alexander's trash folder, so the user can get it back. Allowed {may.Delete.Describe()}.",
				new JsonObject {
					["path"] = Property("string", "The file or folder to delete.")
				}, "path"));
		}

		return tools;
	}

	// Runs one tool call: the result (text, or blocks for an image or PDF),
	// or an error the AI can act on.
	public async Task<(JsonNode Content, bool IsError)> RunAsync(string name, JsonObject? input) {
		newAiFolder = null;

		try {
			switch (name) {
				case "create_folder": return (CreateFolder(ResolveNew(Text(input, "path"))), false);
				case "write_file": return (WriteFile(ResolveNew(Text(input, "path")), Text(input, "content")), false);
				case "copy_path": return (Copy(Resolve(Text(input, "from")), ResolveNew(Text(input, "to"))), false);
				case "edit_file": return (EditFile(Resolve(Text(input, "path")), Text(input, "old_text"), Text(input, "new_text"), Flag(input, "replace_all")), false);
				case "move_path": return (Move(Resolve(Text(input, "from")), ResolveNew(Text(input, "to"))), false);
				case "delete_path": return (Delete(Resolve(Text(input, "path"))), false);
			}

			if (used >= MaxCharsPerStep) {
				return ($"The reading limit for this step ({MaxCharsPerStep:N0} characters) is used up. Answer with what you have, saying what you couldn't check.", true);
			}

			if (name == "run_command") {
				return (Counted(await RunCommandAsync(Text(input, "command"), Text(input, "folder"), Math.Clamp(Number(input, "timeout_seconds") ?? DefaultCommandSeconds, 1, MaxCommandSeconds))), false);
			}

			if (name == "read_file" && Resolve(Text(input, "path")) is var file && Media(file) is { } media) {
				return (media, false);
			}

			var result = name switch {
				"list_folder" => ListFolder(Resolve(Text(input, "path")), Math.Clamp(Number(input, "depth") ?? 2, 1, 4)),
				"read_file" => ReadFile(Resolve(Text(input, "path")), Math.Max(1, Number(input, "start_line") ?? 1), Math.Clamp(Number(input, "max_lines") ?? DefaultReadLines, 1, MaxReadLines)),
				"find_in_files" => Find(Resolve(Text(input, "path")), Text(input, "text"), Text(input, "file_pattern")),
				_ => throw new ArgumentException($"There's no tool named {name}.")
			};

			return (Counted(result), false);
		}
		catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception) {
			Log.Add($"(couldn't: {exception.Message})");
			return (exception.Message, true);
		}
	}

	// Over what's left of the reading limit: cut, and say so.
	private JsonNode Counted(string result) {
		var left = MaxCharsPerStep - used;

		if (result.Length > left) {
			result = result[..left] + "\n… (cut: the step's reading limit was reached)";
		}

		used += result.Length;
		return JsonValue.Create(result)!;
	}

	// --- paths ----------------------------------------------------------------

	// A path inside one of the allowed folders, or an error saying which they are.
	private string Resolve(string path) {
		if (allowed.Count == 0) {
			throw new ArgumentException("No folders are open to this step.");
		}

		var candidates = Path.IsPathRooted(path)
			? new List<string> { Path.GetFullPath(path) }
			: allowed.Select(root => Path.GetFullPath(Path.Combine(root, path))).ToList();

		foreach (var full in candidates) {
			var trimmed = full.TrimEnd('\\', '/');

			if (Inside(trimmed, orRoot: true) && (File.Exists(trimmed) || Directory.Exists(trimmed))) {
				return trimmed;
			}
		}

		throw new ArgumentException(Path.IsPathRooted(path) && !Inside(Path.GetFullPath(path).TrimEnd('\\', '/'), orRoot: true)
			? $"{path} is outside the folders open to this step: {string.Join("; ", allowed)}."
			: $"{path} wasn't found in {string.Join("; ", allowed)}.");
	}

	// A path for something new: inside an allowed folder (it needn't exist
	// yet), and not inside .git and the like.
	private string ResolveNew(string path) {
		if (allowed.Count == 0) {
			throw new ArgumentException("No folders are open to this step.");
		}

		if (string.IsNullOrWhiteSpace(path)) {
			throw new ArgumentException("A path is needed.");
		}

		var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(allowed[0], path)).TrimEnd('\\', '/');

		if (!Inside(full, orRoot: false)) {
			throw new ArgumentException($"{path} is outside the folders this step may write in: {string.Join("; ", allowed)}.");
		}

		CheckWritable(full);
		return full;
	}

	private bool Inside(string full, bool orRoot) {
		return allowed.Any(root => (orRoot && full.Equals(root, StringComparison.OrdinalIgnoreCase))
			|| full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
	}

	private static void CheckWritable(string full) {
		if (full.Split(Path.DirectorySeparatorChar).Any(part => part is ".git" or ".vs" or ".alexander")) {
			throw new ArgumentException($"{full} is inside a tool's own folder (.git, .vs, .alexander) - nothing is written there.");
		}

		if (Path.GetFileName(full).Equals(MarkerName, StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException($"{full} is Alexander's mark for an AI folder - it's left alone.");
		}
	}

	// --- AI folders (internal vs external) ------------------------------------------

	// The hidden file that marks an AI folder: a folder an AI step made.
	// Everything in one is internal; everything else is external.
	public const string MarkerName = ".alexander-ai";

	// Inside an AI folder (or one itself)? Looks up from the path (or the
	// nearest folder above it that exists), as far as the allowed folders go.
	private bool IsInternal(string path) {
		var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);

		while (!string.IsNullOrEmpty(directory) && Inside(directory, orRoot: true)) {
			if (File.Exists(Path.Combine(directory, MarkerName))) {
				return true;
			}

			directory = Path.GetDirectoryName(directory);
		}

		// An allowed folder that's inside an AI folder itself.
		return !string.IsNullOrEmpty(directory) && HasMarkerAbove(directory);
	}

	private static bool HasMarkerAbove(string directory) {
		for (var current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)) {
			if (File.Exists(Path.Combine(current, MarkerName))) {
				return true;
			}
		}

		return false;
	}

	// The AI folder directly in this folder, if there is one (one per folder).
	private static string? AiFolderIn(string folder) {
		try {
			return Directory.EnumerateDirectories(folder).FirstOrDefault(child => File.Exists(Path.Combine(child, MarkerName)));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	// The AI folders in (or holding) the allowed folders, a few levels down - for the system prompt.
	public IReadOnlyList<string> AiFolders() {
		var found = new List<string>();

		foreach (var root in allowed) {
			if (HasMarkerAbove(root)) {
				found.Add(root);
				continue;
			}

			var pending = new Queue<(string Folder, int Depth)>([(root, 0)]);

			while (pending.TryDequeue(out var item) && found.Count < 50) {
				IEnumerable<string> children;

				try {
					children = Directory.EnumerateDirectories(item.Folder).ToList();
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
					continue;
				}

				foreach (var child in children) {
					var name = Path.GetFileName(child);

					if (File.Exists(Path.Combine(child, MarkerName))) {
						found.Add(child);
					} else if (item.Depth < 3 && !SkippedFolders.Contains(name) && !name.StartsWith('.')) {
						pending.Enqueue((child, item.Depth + 1));
					}
				}
			}
		}

		return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
	}

	// The folder that will become an AI folder when it's made (set by
	// CheckMayCreate, marked by EnsureFolder).
	private string? newAiFolder;

	// Before making something new at target (a file or folder that doesn't
	// exist yet): may it go there? Inside an AI folder needs Create -
	// internal. Outside one: a new folder there becomes an AI folder (one per
	// folder; needs Create - internal), else it needs Create - external.
	// asFolder: target itself is a folder to make.
	private void CheckMayCreate(string target, bool asFolder) {
		newAiFolder = null;

		// The nearest folder that's there already, and the first one to make
		// below it on the way to target (target itself for a folder).
		var existing = Path.GetDirectoryName(target);
		var first = asFolder ? target : null;

		while (!string.IsNullOrEmpty(existing) && !Directory.Exists(existing)) {
			first = existing;
			existing = Path.GetDirectoryName(existing);
		}

		if (string.IsNullOrEmpty(existing)) {
			throw new ArgumentException($"{target} isn't on a drive that's there.");
		}

		if (IsInternal(existing)) {
			if (!may.Create.Internal && !own.Contains(existing)) {
				throw new ArgumentException($"This worker's \"Create - internal\" permission is off, so nothing new can be made in {Short(existing)}. List it for the user in your TODO block (they can turn it on in the Permissions menu).");
			}

			return;
		}

		// Straight into an outside folder: external.
		if (first is null) {
			if (!may.Create.External && !own.Contains(existing)) {
				var ai = AiFolderIn(existing);
				throw new ArgumentException($"{Short(existing)} isn't inside an AI folder, and this worker's \"Create - external\" permission is off. " +
					(ai is not null
						? $"Put it inside the AI folder there, {Short(ai)}."
						: $"Make an AI folder there first (create_folder {Path.Combine(existing, "AI")}, or a better name) and put it inside.") +
					" Or list it for the user in your TODO block.");
			}

			return;
		}

		// A new folder in an outside folder: an AI folder, if that folder has none yet.
		var already = AiFolderIn(existing);

		if (already is null) {
			if (!may.Create.Internal && !may.Create.External) {
				throw new ArgumentException($"This worker's \"Create\" permissions are off, so no folder can be made in {Short(existing)}. List it for the user in your TODO block.");
			}

			if (may.Create.Internal) {
				newAiFolder = first;
			}

			return;
		}

		if (!may.Create.External) {
			throw new ArgumentException($"{Short(existing)} already has an AI folder, {Short(already)} - only one per folder, so work inside that one (or list it for the user in your TODO block).");
		}
	}

	// Writes the mark into a folder this step just made.
	private static void MarkAiFolder(string folder) {
		var marker = Path.Combine(folder, MarkerName);
		File.WriteAllText(marker, $"An AI folder: made by an Alexander AI step on {DateTime.Now:yyyy-MM-dd HH:mm}. Everything in it counts as internal for AI step permissions.\n");
		File.SetAttributes(marker, File.GetAttributes(marker) | FileAttributes.Hidden);
	}

	// Before changing, moving or deleting something that was already there:
	// only when the worker's permissions allow it there (inside an AI folder
	// or not), or it's something this step made; never a root, a worker file
	// or a tool's own folder. scope: the permission for this kind of change;
	// permission: its name in the Permissions menu.
	private void CheckMayChange(string path, string what, AiScope scope, string permission) {
		CheckWritable(path);

		if (allowed.Any(root => path.Equals(root, StringComparison.OrdinalIgnoreCase))) {
			throw new ArgumentException($"{path} is one of the step's own folders - it can't be {what}.");
		}

		if (path.EndsWith(".wrk", StringComparison.OrdinalIgnoreCase)
			|| (Directory.Exists(path) && Directory.EnumerateFiles(path, "*.wrk", SearchOption.AllDirectories).Any())) {
			throw new ArgumentException($"{Short(path)} is or holds a worker file (.wrk) - Alexander keeps those; change them in the Worker window.");
		}

		var inside = IsInternal(path);

		if (!scope.Allows(inside) && !own.Contains(path)) {
			var which = $"{permission} - {(inside ? "internal" : "external")}";
			throw new ArgumentException($"{Short(path)} is {(inside ? "inside an AI folder" : "outside any AI folder")}, and this worker's \"{which}\" permission is off, so it can't be {what}. " +
				$"Make a copy in an AI folder and change that, or list the change for the user in your TODO block (they can turn \"{which}\" on in the Permissions menu).");
		}
	}

	// "Assets\X.cs" when it's inside an allowed folder, else the full path.
	private string Short(string path) {
		var root = allowed.FirstOrDefault(root => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
		return root is null ? path : Path.GetRelativePath(root, path);
	}

	// --- looking ----------------------------------------------------------------

	private string ListFolder(string path, int depth) {
		if (!Directory.Exists(path)) {
			throw new ArgumentException($"{path} is a file, not a folder - use read_file.");
		}

		var lines = new StringBuilder($"{path}:");
		var queue = new Queue<(string Path, int Depth)>([(path, 0)]);
		var listed = 0;
		var more = 0;

		while (queue.Count > 0) {
			var (current, level) = queue.Dequeue();
			List<FileSystemInfo> entries;

			try {
				entries = new DirectoryInfo(current).EnumerateFileSystemInfos()
					.Where(entry => !entry.Attributes.HasFlag(FileAttributes.Hidden) && !entry.Attributes.HasFlag(FileAttributes.System))
					.Where(entry => !entry.Name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
					.OrderBy(entry => entry is FileInfo)
					.ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
					.ToList();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				lines.Append($"\n  {Path.GetRelativePath(path, current)}\\ (can't be listed: {exception.Message})");
				continue;
			}

			var files = entries.OfType<FileInfo>().ToList();
			var shown = files.Take(MaxFilesPerFolder).ToList();

			foreach (var entry in entries.Where(entry => entry is DirectoryInfo).Concat(shown)) {
				if (listed >= MaxListed) {
					more++;
					continue;
				}

				var relative = Path.GetRelativePath(path, entry.FullName);

				if (entry is DirectoryInfo directory) {
					var skipped = SkippedFolders.Contains(directory.Name);
					lines.Append($"\n  {relative}\\{(skipped ? "  (not listed: build output or cache)" : "")}");

					if (!skipped && level + 1 < depth) {
						queue.Enqueue((directory.FullName, level + 1));
					}
				} else if (entry is FileInfo file) {
					lines.Append($"\n  {relative}  ({file.Length:N0} bytes)");
				}

				listed++;
			}

			if (files.Count > shown.Count && listed < MaxListed) {
				var kinds = files.Skip(shown.Count)
					.GroupBy(file => file.Extension.Length > 0 ? file.Extension.ToLowerInvariant() : "(no extension)")
					.OrderByDescending(group => group.Count())
					.Select(group => $"{group.Count()} {group.Key}");

				lines.Append($"\n  {Path.GetRelativePath(path, current)}\\… {files.Count - shown.Count} more files ({string.Join(", ", kinds)})");
			}
		}

		if (more > 0) {
			lines.Append($"\n  … and {more} more entries (list a subfolder to see them)");
		}

		Log.Add($"listed {Short(path)} ({depth} level{(depth == 1 ? "" : "s")})");
		return lines.ToString();
	}

	// An image or PDF, as blocks the AI sees (null for anything else).
	private JsonArray? Media(string path) {
		var extension = Path.GetExtension(path);
		var isPdf = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

		if (Directory.Exists(path) || (!isPdf && !ImageTypes.ContainsKey(extension))) {
			return null;
		}

		var length = new FileInfo(path).Length;

		if (!isPdf && length > MaxImageBytes) {
			throw new ArgumentException($"{Short(path)} is {length:N0} bytes - images can be at most {MaxImageBytes:N0}.");
		}

		if (mediaBytes + length > MaxMediaBytesPerStep) {
			throw new ArgumentException($"{Short(path)} ({length:N0} bytes) would go over the {MaxMediaBytesPerStep / 1_000_000} MB of images and PDFs one step may look at ({mediaBytes:N0} bytes used).");
		}

		var bytes = File.ReadAllBytes(path);
		int tokens;
		string described;
		JsonObject block;
		var data = Convert.ToBase64String(bytes);

		if (isPdf) {
			var pages = PdfPages(bytes);

			if (pdfPages + pages > MaxPdfPagesPerStep) {
				throw new ArgumentException($"{Short(path)} has about {pages} pages - over the {MaxPdfPagesPerStep} PDF pages one step may look at ({pdfPages} used).");
			}

			pdfPages += pages;
			tokens = pages * TokensPerPdfPage;
			described = $"PDF, about {pages} page{(pages == 1 ? "" : "s")}";
			block = new JsonObject {
				["type"] = "document",
				["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "application/pdf", ["data"] = data }
			};
		} else {
			var (width, height) = ImageSize(bytes);
			tokens = ImageTokens(width, height);
			described = width > 0 ? $"image, {width}x{height}" : "image";
			block = new JsonObject {
				["type"] = "image",
				["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = ImageTypes[extension], ["data"] = data }
			};
		}

		mediaBytes += length;
		MediaDataChars += data.Length;
		MediaTokens += tokens;
		Log.Add($"looked at {Short(path)} ({described})");

		return [
			new JsonObject { ["type"] = "text", ["text"] = $"{path} - {described}, {length:N0} bytes:" },
			block
		];
	}

	// Roughly: images are scaled to fit 1568 px, about 750 pixels a token.
	private static int ImageTokens(int width, int height) {
		if (width <= 0 || height <= 0) {
			return 1600;
		}

		var scale = Math.Min(1.0, 1568.0 / Math.Max(width, height));
		return Math.Max(100, (int)(width * scale * (height * scale) / 750));
	}

	// Width and height from a PNG, GIF or JPEG header; (0, 0) when unknown.
	private static (int Width, int Height) ImageSize(byte[] bytes) {
		try {
			if (bytes.Length > 24 && bytes[0] == 0x89 && bytes[1] == (byte)'P') {
				return ((bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19], (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23]);
			}

			if (bytes.Length > 10 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I') {
				return (bytes[6] | (bytes[7] << 8), bytes[8] | (bytes[9] << 8));
			}

			if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8) {
				for (var at = 2; at + 9 < bytes.Length;) {
					if (bytes[at] != 0xFF) {
						at++;
						continue;
					}

					var marker = bytes[at + 1];
					var size = (bytes[at + 2] << 8) | bytes[at + 3];

					if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC) {
						return ((bytes[at + 7] << 8) | bytes[at + 8], (bytes[at + 5] << 8) | bytes[at + 6]);
					}

					at += 2 + size;
				}
			}
		}
		catch (IndexOutOfRangeException) {
			// A damaged header: unknown.
		}

		return (0, 0);
	}

	// Pages in a PDF, roughly: its /Type /Page objects, else by size.
	private static int PdfPages(byte[] bytes) {
		var text = Encoding.Latin1.GetString(bytes);
		var pages = Regex.Matches(text, @"/Type\s*/Page(?![a-zA-Z])").Count;
		return pages > 0 ? pages : (int)Math.Max(1, bytes.Length / 60_000);
	}

	private string ReadFile(string path, int startLine, int maxLines) {
		if (Directory.Exists(path)) {
			throw new ArgumentException($"{path} is a folder - use list_folder.");
		}

		var info = new FileInfo(path);

		if (info.Length > MaxFileBytes) {
			throw new ArgumentException($"{Short(path)} is {info.Length:N0} bytes - too big to read here. Search it with find_in_files instead.");
		}

		if (LooksBinary(path)) {
			throw new ArgumentException($"{Short(path)} isn't a text file, image or PDF ({info.Length:N0} bytes).");
		}

		var all = File.ReadAllLines(path);
		var first = Math.Min(startLine, Math.Max(1, all.Length));
		var last = Math.Min(all.Length, first + maxLines - 1);
		var text = new StringBuilder($"{path} - lines {first}-{last} of {all.Length}:");

		for (var line = first; line <= last; line++) {
			text.Append($"\n{line,5}  {all[line - 1]}");
		}

		if (last < all.Length) {
			text.Append($"\n… {all.Length - last} more lines (read on with start_line {last + 1})");
		}

		Log.Add($"read {Short(path)}, lines {first}-{last} of {all.Length}");
		return text.ToString();
	}

	private string Find(string path, string text, string? pattern) {
		if (text.Trim().Length == 0) {
			throw new ArgumentException("find_in_files needs some text to look for.");
		}

		if (!Directory.Exists(path)) {
			throw new ArgumentException($"{path} is a file - use read_file.");
		}

		var matches = new StringBuilder();
		var count = 0;
		var searched = 0;
		var pending = new Stack<string>([path]);
		var glob = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();

		while (pending.TryPop(out var folder) && count < MaxMatches && searched < MaxSearchFiles) {
			try {
				foreach (var child in Directory.EnumerateDirectories(folder)) {
					var name = Path.GetFileName(child);

					if (!SkippedFolders.Contains(name) && !name.StartsWith('.')) {
						pending.Push(child);
					}
				}

				foreach (var file in Directory.EnumerateFiles(folder, glob)) {
					if (count >= MaxMatches || searched >= MaxSearchFiles) {
						break;
					}

					if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || new FileInfo(file).Length > MaxFileBytes || LooksBinary(file)) {
						continue;
					}

					searched++;
					var number = 0;

					foreach (var line in File.ReadLines(file)) {
						number++;

						if (line.Contains(text, StringComparison.OrdinalIgnoreCase)) {
							var shown = line.Trim();
							matches.Append($"\n{Path.GetRelativePath(path, file)}:{number}: {(shown.Length <= 200 ? shown : shown[..200] + " …")}");

							if (++count >= MaxMatches) {
								break;
							}
						}
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder or file that can't be read: skip it.
			}
		}

		Log.Add($"searched {Short(path)} for \"{text}\"{(glob == "*" ? "" : $" in {glob}")}: {count}{(count >= MaxMatches ? "+" : "")} match{(count == 1 ? "" : "es")}");

		return count == 0
			? $"No matches for \"{text}\" in {searched:N0} files under {path}."
			: $"{count}{(count >= MaxMatches ? "+ (stopped at the limit)" : "")} matches for \"{text}\" under {path}:{matches}";
	}

	// --- making and changing ------------------------------------------------------

	// How a file was left: undo only touches it while it's still like that.
	private readonly record struct Stamp(DateTime WrittenUtc, long Length);

	private static Stamp? StampOf(string path) {
		return File.Exists(path) ? new Stamp(File.GetLastWriteTimeUtc(path), new FileInfo(path).Length) : null;
	}

	// A new file: undo deletes it, if it's still as left.
	private void NoteNewFile(string path) {
		own.Add(path);
		var left = StampOf(path);

		changes.Add(new Change(path, () => {
			if (!File.Exists(path)) {
				return null;
			}

			if (StampOf(path) != left) {
				return "changed since";
			}

			File.Delete(path);
			return null;
		}));
	}

	// Backs a file up, changes it, and notes how to put the old one back
	// (if the file's still as the change left it).
	private void ChangeFile(string path, Action change) {
		var backup = BackupPath(path);
		Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
		File.Copy(path, backup);
		change();
		var left = StampOf(path);

		changes.Add(new Change(path, () => {
			if (File.Exists(path) && StampOf(path) != left) {
				return "changed since";
			}

			File.Copy(backup, path, overwrite: true);
			return null;
		}));
	}

	private string BackupPath(string path) {
		var trash = trashRoot ?? Path.Combine(Path.GetTempPath(), "Alexander", "trash");
		return Path.Combine(trash, $"ai-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}", Path.GetFileName(path));
	}

	// Creates the folder and any missing ones above it, noting each it made.
	private void EnsureFolder(string folder) {
		if (Directory.Exists(folder)) {
			return;
		}

		if (File.Exists(folder)) {
			throw new ArgumentException($"{Short(folder)} is a file, so it can't hold a folder.");
		}

		if (Path.GetDirectoryName(folder) is { } parent && parent != folder) {
			EnsureFolder(parent);
		}

		Directory.CreateDirectory(folder);
		own.Add(folder);

		var marked = newAiFolder is not null && folder.Equals(newAiFolder, StringComparison.OrdinalIgnoreCase);

		if (marked) {
			MarkAiFolder(folder);
			Log.Add($"made {Short(folder)}\\ an AI folder");
		}

		changes.Add(new Change(folder, () => {
			if (!Directory.Exists(folder)) {
				return null;
			}

			// An AI folder's own mark doesn't count as something in it.
			var marker = Path.Combine(folder, MarkerName);

			if (Directory.EnumerateFileSystemEntries(folder).Any(entry => !entry.Equals(marker, StringComparison.OrdinalIgnoreCase))) {
				return "has other things in it now";
			}

			if (File.Exists(marker)) {
				File.SetAttributes(marker, FileAttributes.Normal);
				File.Delete(marker);
			}

			Directory.Delete(folder);
			return null;
		}));
	}

	private string CreateFolder(string path) {
		if (Directory.Exists(path)) {
			return $"{path} already exists{(File.Exists(Path.Combine(path, MarkerName)) ? " (an AI folder)" : IsInternal(path) ? " (inside an AI folder)" : "")}.";
		}

		CheckMayCreate(path, asFolder: true);
		var aiFolder = newAiFolder;
		EnsureFolder(path);
		newAiFolder = null;
		Log.Add($"created {Short(path)}\\");
		return $"Created {path}{(aiFolder is not null ? $" - {aiFolder} is a new AI folder, so everything in it is internal" : "")}.";
	}

	private string WriteFile(string path, string content) {
		if (Directory.Exists(path)) {
			throw new ArgumentException($"{Short(path)} is a folder.");
		}

		if (content.Length > MaxWriteChars) {
			throw new ArgumentException($"That's {content.Length:N0} characters - at most {MaxWriteChars:N0} per file.");
		}

		var existed = File.Exists(path);
		var lines = content.Length == 0 ? 0 : content.Split('\n').Length;

		if (existed) {
			CheckMayChange(path, "overwritten", may.Overwrite, "Overwrite");
			newAiFolder = null;
			ChangeFile(path, () => File.WriteAllText(path, content));
			NoteFile(path, own.Contains(path) ? "rewritten" : "replaced");
			Log.Add($"{(own.Contains(path) ? "wrote" : "replaced")} {Short(path)} ({lines} line{(lines == 1 ? "" : "s")})");
			return $"Wrote {path} ({content.Length:N0} characters); the old version is backed up.";
		}

		CheckMayCreate(path, asFolder: false);
		EnsureFolder(Path.GetDirectoryName(path)!);
		newAiFolder = null;
		File.WriteAllText(path, content);
		NoteNewFile(path);
		NoteFile(path, "created");
		Log.Add($"wrote {Short(path)} ({lines} line{(lines == 1 ? "" : "s")})");
		return $"Wrote {path} ({content.Length:N0} characters).";
	}

	private string Copy(string from, string to) {
		if (File.Exists(to) || Directory.Exists(to)) {
			throw new ArgumentException($"{Short(to)} already exists - copies only go to a new path." +
				(Directory.Exists(to) ? $" To put it inside that folder, give the full new name, like {Path.Combine(to, Path.GetFileName(from))}." : ""));
		}

		if (File.Exists(from)) {
			var length = new FileInfo(from).Length;
			CheckCopyLimit(1, length);
			CheckMayCreate(to, asFolder: false);
			EnsureFolder(Path.GetDirectoryName(to)!);
			newAiFolder = null;
			File.Copy(from, to, overwrite: false);
			NoteNewFile(to);
			NoteFile(to, "copied");
			(copiedFiles, copiedBytes) = (copiedFiles + 1, copiedBytes + length);
			Log.Add($"copied {Short(from)} to {Short(to)}");
			return $"Copied {from} to {to}.";
		}

		if (to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException("A folder can't be copied into itself.");
		}

		// Everything, hidden files too; links aren't followed.
		var options = new EnumerationOptions {
			RecurseSubdirectories = true,
			AttributesToSkip = FileAttributes.ReparsePoint,
			IgnoreInaccessible = true
		};

		var folders = Directory.EnumerateDirectories(from, "*", options).ToList();

		// An AI folder's mark isn't copied: the copy is an AI folder only if
		// it's made as one (CheckMayCreate), so there's still one per folder.
		var files = Directory.EnumerateFiles(from, "*", options)
			.Where(file => !Path.GetFileName(file).Equals(MarkerName, StringComparison.OrdinalIgnoreCase))
			.Select(file => new FileInfo(file))
			.ToList();
		CheckCopyLimit(files.Count, files.Sum(file => file.Length));

		CheckMayCreate(to, asFolder: true);
		EnsureFolder(to);
		newAiFolder = null;

		foreach (var folder in folders) {
			EnsureFolder(Path.Combine(to, Path.GetRelativePath(from, folder)));
		}

		foreach (var file in files) {
			var target = Path.Combine(to, Path.GetRelativePath(from, file.FullName));
			EnsureFolder(Path.GetDirectoryName(target)!);
			File.Copy(file.FullName, target, overwrite: false);
			NoteNewFile(target);
			NoteFile(target, "copied");
			(copiedFiles, copiedBytes) = (copiedFiles + 1, copiedBytes + file.Length);
		}

		var size = files.Sum(file => file.Length);
		Log.Add($"copied {Short(from)}\\ to {Short(to)}\\ ({files.Count:N0} file{(files.Count == 1 ? "" : "s")}, {size:N0} bytes)");
		return $"Copied {from} to {to}: {files.Count:N0} files in {folders.Count:N0} subfolders, {size:N0} bytes.";
	}

	private void CheckCopyLimit(int files, long bytes) {
		if (copiedFiles + files > MaxCopyFiles || copiedBytes + bytes > MaxCopyBytes) {
			throw new ArgumentException($"That's {files:N0} files / {bytes:N0} bytes - over what one step may copy ({MaxCopyFiles:N0} files / {MaxCopyBytes / (1024 * 1024)} MB, {copiedFiles:N0} files used). Copy a smaller part, or leave it as a TODO for the user.");
		}
	}

	private string EditFile(string path, string oldText, string newText, bool replaceAll) {
		if (Directory.Exists(path)) {
			throw new ArgumentException($"{Short(path)} is a folder.");
		}

		CheckMayChange(path, "edited", may.Edit, "Edit");

		if (oldText.Length == 0) {
			throw new ArgumentException("edit_file needs the old_text to replace.");
		}

		if (LooksBinary(path)) {
			throw new ArgumentException($"{Short(path)} isn't a text file.");
		}

		// Keep the file's BOM, if it had one, and its line endings.
		var bytes = File.ReadAllBytes(path);
		var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
		var text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));

		if (CountOf(text, oldText) == 0 && text.Contains("\r\n") && !oldText.Contains("\r\n")) {
			oldText = oldText.Replace("\n", "\r\n");
			newText = newText.Replace("\r\n", "\n").Replace("\n", "\r\n");
		}

		var count = CountOf(text, oldText);

		if (count == 0) {
			throw new ArgumentException($"old_text wasn't found in {Short(path)}. Read the file again and copy the text exactly.");
		}

		if (count > 1 && !replaceAll) {
			throw new ArgumentException($"old_text appears {count} times in {Short(path)}. Give more of the surrounding text, or set replace_all.");
		}

		ChangeFile(path, () => File.WriteAllText(path, text.Replace(oldText, newText, StringComparison.Ordinal), new UTF8Encoding(bom)));
		NoteFile(path, "edited");
		Log.Add($"edited {Short(path)}{(count > 1 ? $" ({count} places)" : "")}");
		return $"Edited {path}: replaced {count} occurrence{(count == 1 ? "" : "s")}.";
	}

	private string Move(string from, string to) {
		// Same folder = a rename; anywhere else = a move.
		var rename = string.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase);
		CheckMayChange(from, rename ? "renamed" : "moved to another folder", rename ? may.Rename : may.Move, rename ? "Rename" : "Move");

		if (File.Exists(to) || Directory.Exists(to)) {
			throw new ArgumentException($"{Short(to)} already exists - give a new path.");
		}

		if (to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException("A folder can't be moved into itself.");
		}

		// Moving somewhere else is like making it there.
		if (!rename) {
			CheckMayCreate(to, asFolder: false);
		}

		EnsureFolder(Path.GetDirectoryName(to)!);
		newAiFolder = null;
		MoveAny(from, to);

		if (own.Remove(from)) {
			own.Add(to);
		}

		changes.Add(new Change(to, () => {
			if (File.Exists(from) || Directory.Exists(from)) {
				return $"something new is at {from}";
			}

			if (!File.Exists(to) && !Directory.Exists(to)) {
				return "it's gone";
			}

			MoveAny(to, from);
			return null;
		}));

		NoteFile(to, $"moved here from {Short(from)}");
		Log.Add($"moved {Short(from)} to {Short(to)}");
		return $"Moved {from} to {to}.";
	}

	private string Delete(string path) {
		CheckMayChange(path, "deleted", may.Delete, "Delete");
		var trash = BackupPath(path);
		Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
		MoveAny(path, trash);
		own.Remove(path);

		changes.Add(new Change(path, () => {
			if (File.Exists(path) || Directory.Exists(path)) {
				return "something new is there now";
			}

			MoveAny(trash, path);
			return null;
		}));

		NoteFile(path, "deleted (in Alexander's trash)");
		Log.Add($"deleted {Short(path)} (kept in Alexander's trash)");
		return $"Deleted {path} - it's in Alexander's trash ({trash}), and undo brings it back.";
	}

	// A move that also works across drives (folders: copy, then delete).
	private static void MoveAny(string from, string to) {
		if (File.Exists(from)) {
			File.Move(from, to);
			return;
		}

		try {
			Directory.Move(from, to);
		}
		catch (IOException) when (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase)) {
			CopyFolder(from, to);
			Directory.Delete(from, recursive: true);
		}
	}

	private static void CopyFolder(string from, string to) {
		Directory.CreateDirectory(to);

		foreach (var folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) {
			Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
		}

		foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) {
			File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
		}
	}

	private static int CountOf(string text, string part) {
		var count = 0;

		for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) {
			count++;
		}

		return count;
	}

	// Undoes a step's changes, newest first; each is skipped (and named) if
	// something has changed since. Says what it did.
	public static string Undo(IReadOnlyList<Change> changes) {
		var undone = 0;
		var left = new List<string>();

		foreach (var change in changes.Reverse()) {
			try {
				if (change.Undo() is { } why) {
					left.Add($"{change.Path} ({why})");
				} else {
					undone++;
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				left.Add($"{change.Path} ({exception.Message})");
			}
		}

		var text = $"Undid {undone} change{(undone == 1 ? "" : "s")} the AI step made.";
		return left.Count == 0 ? text : text + $" Left {left.Count}:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", left);
	}

	// --- running ------------------------------------------------------------------

	private async Task<string> RunCommandAsync(string command, string folder, int seconds) {
		if (command.Trim().Length == 0) {
			throw new ArgumentException("run_command needs a command line.");
		}

		var where = string.IsNullOrWhiteSpace(folder) ? allowed.FirstOrDefault() ?? throw new ArgumentException("No folders are open to this step.") : Resolve(folder);

		if (!Directory.Exists(where)) {
			throw new ArgumentException($"{Short(where)} is a file - give the folder to run in.");
		}

		var start = OperatingSystem.IsWindows()
			? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/s", "/c", command } }
			: new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };

		start.WorkingDirectory = where;
		start.RedirectStandardInput = true;
		start.RedirectStandardOutput = true;
		start.RedirectStandardError = true;
		start.UseShellExecute = false;
		start.CreateNoWindow = true;

		var output = new StringBuilder();
		var gate = new object();

		void Take(string? line) {
			if (line is null) {
				return;
			}

			lock (gate) {
				output.AppendLine(line);

				// Keep the start and the end; the middle goes.
				if (output.Length > MaxCommandOutput * 4) {
					output.Remove(MaxCommandOutput / 4, output.Length - MaxCommandOutput * 2);
					output.Insert(MaxCommandOutput / 4, "\n… (output cut) …\n");
				}
			}
		}

		var clock = Stopwatch.StartNew();
		using var process = new Process { StartInfo = start };
		process.OutputDataReceived += (_, data) => Take(data.Data);
		process.ErrorDataReceived += (_, data) => Take(data.Data);
		process.Start();
		process.StandardInput.Close();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
		var stopped = false;

		try {
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException) {
			stopped = true;

			try {
				process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException) {
				// It ended meanwhile.
			}

			await process.WaitForExitAsync(CancellationToken.None);
		}

		process.WaitForExit();
		cancellationToken.ThrowIfCancellationRequested();

		string text;

		lock (gate) {
			text = output.ToString().TrimEnd();
		}

		if (text.Length > MaxCommandOutput) {
			text = text[..(MaxCommandOutput / 5)] + "\n… (output cut) …\n" + text[^(MaxCommandOutput * 4 / 5)..];
		}

		var took = $"{clock.Elapsed.TotalSeconds:0.#} s";
		var shownCommand = command.Length <= 120 ? command : command[..120] + " …";
		Log.Add(stopped
			? $"ran {shownCommand} in {Short(where)}: stopped after {seconds} s"
			: $"ran {shownCommand} in {Short(where)}: exit code {process.ExitCode} ({took})");

		return (stopped ? $"Stopped after {seconds} s (timeout) - it didn't finish." : $"Exit code {process.ExitCode} after {took}.")
			+ (text.Length == 0 ? " No output." : $" Output:\n{text}");
	}

	// --- input --------------------------------------------------------------------

	// A NUL byte in the first 8 KB: not text.
	private static bool LooksBinary(string path) {
		using var stream = File.OpenRead(path);
		var buffer = new byte[8192];
		var read = stream.Read(buffer, 0, buffer.Length);
		return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
	}

	private static string Text(JsonObject? input, string key) {
		return input?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
	}

	private static bool Flag(JsonObject? input, string key) {
		return input?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
	}

	private static int? Number(JsonObject? input, string key) {
		return input?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number
			: input?[key] is JsonValue other && other.TryGetValue<double>(out var real) ? (int)real
			: null;
	}
}
